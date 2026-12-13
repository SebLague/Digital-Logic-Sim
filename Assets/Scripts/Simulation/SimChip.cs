using System;
using System.Linq;
using System.Collections.Generic;
using DLS.Description;

namespace DLS.Simulation
{
	public class SimChip
	{
		public readonly ChipType ChipType;
		public readonly int ID;
		internal Definition Template;
		internal Region Region;
		internal int Entry, Exit;
		internal int LastReadAddress = -1;
		internal long PulseDue = -1;
		internal int CreationIndex;
		int nextIndex;
		public void Restart()
		{
			numInputsReady = 0;
			Region = null;
			LastReadAddress = -1;
			PulseDue = -1;
			foreach (var p in InputPins) p.Reset(ID == -1);
			foreach (var p in OutputPins) p.Reset(false);
			if (ChipType == ChipType.dev_Ram_8Bit)
			{
				Span<byte> bytes = stackalloc byte[4];
				for (int i=0;i<256;i++) { Simulator.rng.NextBytes(bytes); InternalState[i] = BitConverter.ToUInt32(bytes); }
				InternalState[256] = 0;
			}
			if (ChipType is ChipType.DisplayRGB or ChipType.DisplayDot) Array.Clear(InternalState,0,InternalState.Length);
			if (ChipType == ChipType.Pulse) Array.Clear(InternalState,1,InternalState.Length-1);
			Array.Sort(SubChips, (a,b)=>a.CreationIndex.CompareTo(b.CreationIndex));
			foreach (var child in SubChips) child.Restart();
		}

		// Some builtin chips, such as RAM, require an internal state for memory
		// (can also be used for other arbitrary chip-specific data)
		public uint[] InternalState { get; private set; } = Array.Empty<uint>();
		public readonly bool IsBuiltin;
		public SimPin[] InputPins = Array.Empty<SimPin>();
		public int numConnectedInputs;

		public int numInputsReady;
		public SimPin[] OutputPins = Array.Empty<SimPin>();
		public SimChip[] SubChips = Array.Empty<SimChip>();


		public SimChip()
		{
			ID = -1;
		}

		public SimChip(ChipDescription desc, int id, uint[] internalState, SimChip[] subChips)
		{
			SubChips = subChips;
			foreach (var child in SubChips) child.CreationIndex = nextIndex++;
			ID = id;
			ChipType = desc.ChipType;
			IsBuiltin = ChipType != ChipType.Custom;

			// ---- Create pins (don't allocate unnecessarily as very many sim chips maybe created!) ----
			if (desc.InputPins.Length > 0)
			{
				InputPins = new SimPin [desc.InputPins.Length];
				for (int i = 0; i < InputPins.Length; i++)
				{
					InputPins[i] = CreateSimPinFromDescription(desc.InputPins[i], true, this);
				}
			}

			if (desc.OutputPins.Length > 0)
			{
				OutputPins = new SimPin [desc.OutputPins.Length];
				for (int i = 0; i < OutputPins.Length; i++)
				{
					OutputPins[i] = CreateSimPinFromDescription(desc.OutputPins[i], false, this);
				}
			}

			// ---- Initialize internal state ----
			const int addressSize_8Bit = 256;

			if (ChipType is ChipType.DisplayRGB)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.DisplayDot)
			{
				// first 256 bits = display buffer, next 256 bits = back buffer, last bit = clock state (to allow edge-trigger behaviour)
				InternalState = new uint[addressSize_8Bit * 2 + 1];
			}
			else if (ChipType is ChipType.dev_Ram_8Bit)
			{
				InternalState = new uint[addressSize_8Bit + 1]; // +1 for clock state (to allow edge-trigger behaviour)

				// Initialize memory contents to random state
				Span<byte> randomBytes = stackalloc byte[4];
				for (int i = 0; i < InternalState.Length - 1; i++)
				{
					Simulator.rng.NextBytes(randomBytes);
					InternalState[i] = BitConverter.ToUInt32(randomBytes);
				}
			}
			// Load in serialized persistent state (rom data, etc.)
			else if (internalState is { Length: > 0 })
			{
				InternalState = (uint[])internalState.Clone();
			}
		}

		internal void ShareRom(uint[] image) => InternalState = image;

		public void UpdateInternalState(uint[] source)
		{
			if (ChipType == ChipType.Rom_256x16)
			{
				if (source.Length != 256) throw new ArgumentException("ROM requires 256 words.");
				InternalState = (uint[])source.Clone();
			}
			else Array.Copy(source, InternalState, source.Length);
			LastReadAddress = -1;
		}


		public void Sim_PropagateInputs()
		{
			int length = InputPins.Length;

			for (int i = 0; i < length; i++)
			{
				InputPins[i].PropagateSignal();
			}
		}

		public void Sim_PropagateOutputs()
		{
			int length = OutputPins.Length;

			for (int i = 0; i < length; i++)
			{
				OutputPins[i].PropagateSignal();
			}

			numInputsReady = 0; // Reset for next frame
		}

		public bool Sim_IsReady() => numInputsReady == numConnectedInputs;
		
		Dictionary<int, SimChip> childMap;
		Dictionary<(int owner,int id), SimPin> pinMap;

		internal void IndexView()
		{
			if (pinMap != null) return;
			childMap = new Dictionary<int,SimChip>();
			pinMap = new Dictionary<(int,int),SimPin>();
			foreach (var p in InputPins) pinMap[(p.ID,0)]=p;
			foreach (var p in OutputPins) pinMap[(p.ID,0)]=p;
			foreach (var c in SubChips)
			{
				childMap.Add(c.ID,c);
				foreach (var p in c.InputPins) pinMap[(c.ID,p.ID)]=p;
				foreach (var p in c.OutputPins) pinMap[(c.ID,p.ID)]=p;
			}
		}

		public (bool success, SimChip chip) TryGetSubChipFromID(int id)
		{
			IndexView();
			return (childMap.TryGetValue(id,out var c), c);
		}

		public SimChip GetSubChipFromID(int id)
		{
			(bool success, SimChip chip) = TryGetSubChipFromID(id);
			if (success) return chip;

			throw new Exception("Failed to find subchip with id " + id);
		}

		public (SimPin pin, SimChip chip) GetSimPinFromAddressWithChip(PinAddress address)
		{
			foreach (SimChip s in SubChips)
			{
				if (s.ID == address.PinOwnerID)
				{
					foreach (SimPin pin in s.InputPins)
					{
						if (pin.ID == address.PinID) return (pin, s);
					}

					foreach (SimPin pin in s.OutputPins)
					{
						if (pin.ID == address.PinID) return (pin, s);
					}
				}
			}

			foreach (SimPin pin in InputPins)
			{
				if (pin.ID == address.PinOwnerID) return (pin, null);
			}

			foreach (SimPin pin in OutputPins)
			{
				if (pin.ID == address.PinOwnerID) return (pin, null);
			}

			throw new Exception("Failed to find pin with address: " + address.PinID + ", " + address.PinOwnerID);
		}

		public SimPin GetSimPinFromAddress(PinAddress address)
		{
			if (pinMap!=null && pinMap.TryGetValue((address.PinOwnerID,address.PinID),out var pin)) return pin;
			return GetSimPinFromAddressWithChip(address).pin;
		}

		public void RemoveSubChip(int id)
		{
			pinMap=null;
			childMap=null;
			SubChips = SubChips.Where(s => s.ID != id).ToArray();
		}


		public void AddPin(SimPin pin, bool isInput)
		{
			pinMap=null;
			childMap=null;
			if (isInput)
			{
				Array.Resize(ref InputPins, InputPins.Length + 1);
				InputPins[^1] = pin;
			}
			else
			{
				Array.Resize(ref OutputPins, OutputPins.Length + 1);
				OutputPins[^1] = pin;
			}
		}

		static SimPin CreateSimPinFromDescription(PinDescription desc, bool isInput, SimChip parent) => new(desc.ID, isInput, parent, (int)desc.BitCount);

		public void RemovePin(int removePinID)
		{
			pinMap=null;
			childMap=null;
			InputPins = InputPins.Where(p => p.ID != removePinID).ToArray();
			OutputPins = OutputPins.Where(p => p.ID != removePinID).ToArray();
		}

		public void AddSubChip(SimChip subChip)
		{
			pinMap=null;
			childMap=null;
			Array.Resize(ref SubChips, SubChips.Length + 1);
			subChip.CreationIndex = nextIndex++;
			SubChips[^1] = subChip;
		}

		public void AddConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			try
			{
				SimPin sourcePin = GetSimPinFromAddress(sourcePinAddress);
				(SimPin targetPin, SimChip targetChip) = GetSimPinFromAddressWithChip(targetPinAddress);


				Array.Resize(ref sourcePin.ConnectedTargetPins, sourcePin.ConnectedTargetPins.Length + 1);
				sourcePin.ConnectedTargetPins[^1] = targetPin;
				targetPin.numInputConnections++;
				if (targetPin.numInputConnections == 1 && targetChip != null) targetChip.numConnectedInputs++;
			}
			catch (Exception)
			{
				// Can fail to find pin if player has edited an existing chip to remove the pin, and then a chip is opened which uses the old version of that modified chip.
				// In that case we just ignore the failure and no connection is made.
			}
		}

		public void RemoveConnection(PinAddress sourcePinAddress, PinAddress targetPinAddress)
		{
			SimPin sourcePin = GetSimPinFromAddress(sourcePinAddress);
			(SimPin removeTargetPin, SimChip targetChip) = GetSimPinFromAddressWithChip(targetPinAddress);

			// Remove first matching connection
			for (int i = 0; i < sourcePin.ConnectedTargetPins.Length; i++)
			{
				if (sourcePin.ConnectedTargetPins[i] == removeTargetPin)
				{
					SimPin[] newArray = new SimPin[sourcePin.ConnectedTargetPins.Length - 1];
					Array.Copy(sourcePin.ConnectedTargetPins, 0, newArray, 0, i);
					Array.Copy(sourcePin.ConnectedTargetPins, i + 1, newArray, i, sourcePin.ConnectedTargetPins.Length - i - 1);
					sourcePin.ConnectedTargetPins = newArray;

					removeTargetPin.numInputConnections -= 1;
					if (removeTargetPin.numInputConnections == 0)
					{
						PinState.SetAllDisconnected(ref removeTargetPin.State);
						removeTargetPin.latestSourceID = -1;
						removeTargetPin.latestSourceParentChipID = -1;
						if (targetChip != null) removeTargetPin.parentChip.numConnectedInputs--;
					}

					break;
				}
			}
		}
	}
}