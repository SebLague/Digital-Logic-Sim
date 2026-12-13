using System;

namespace DLS.Simulation
{
	public class SimPin
	{
		public readonly int ID;
		public readonly SimChip parentChip;
		public readonly bool isInput;
		public uint State;

		public SimPin[] ConnectedTargetPins = Array.Empty<SimPin>();

		// Simulation frame index on which pin last received an input
		public long lastUpdatedFrameIndex = -1;

		// Address of pin from where this pin last received its input
		public int latestSourceID;
		public int latestSourceParentChipID;

		// Number of wires that input their signal to this pin.
		// (In the case of conflicting signals, the pin chooses randomly)
		public int numInputConnections;
		public int numInputsReceivedThisFrame;

		internal int Consumer, Resolver, Fanout;
		internal bool Sent, DrivesConflict;
		internal uint SentValue;
		public readonly int Width;
		internal void Reset(bool keep)
		{
			if (!keep) PinState.SetAllDisconnected(ref State);
			latestSourceID = latestSourceParentChipID = -1;
			lastUpdatedFrameIndex = -1;
			numInputsReceivedThisFrame = 0;
		}

		public SimPin(int id, bool isInput, SimChip parentChip, int width = 1)
		{
			Width = width;
			this.parentChip = parentChip;
			this.isInput = isInput;
			ID = id;
			latestSourceID = -1;
			latestSourceParentChipID = -1;

			PinState.SetAllDisconnected(ref State);
		}

		internal void Copy(SimPin source)
		{
			State = source.State;
			latestSourceID = source.ID;
			latestSourceParentChipID = source.parentChip.ID;
		}

		internal void Resolve(SimPin source, bool useUnion)
		{
			uint union = source.State | State;
			uint both = source.State & State;
			uint z = union >> 16;
			uint value = (((useUnion ? union : both) & ~z) | (union & z)) & 0xffff;
			uint result = value | (both & 0xffff0000);
			if (result != State) Copy(source);
			State = result;
		}

		public bool FirstBitHigh => PinState.FirstBitHigh(State);

		public void PropagateSignal()
		{
			int length = ConnectedTargetPins.Length;
			for (int i = 0; i < length; i++)
			{
				ConnectedTargetPins[i].ReceiveInput(this);
			}
		}

		// Called on sub-chip input pins, or chip dev-pins
		internal void ReceiveInput(SimPin source, bool notify = true)
		{
			// If this is the first input of the frame, reset the received inputs counter to zero
			if (lastUpdatedFrameIndex != Simulator.simulationFrame)
			{
				lastUpdatedFrameIndex = Simulator.simulationFrame;
				numInputsReceivedThisFrame = 0;
			}

			if (numInputsReceivedThisFrame == 0) Copy(source);
			else Resolve(source, Simulator.RandomBool());

			numInputsReceivedThisFrame++;

			// If this is a sub-chip input pin, and has received all of its connections, notify the sub-chip that the input is ready
			if (notify && isInput && numInputsReceivedThisFrame == numInputConnections)
			{
				parentChip.numInputsReady++;
			}
		}
	}
}