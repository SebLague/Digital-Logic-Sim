using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;


namespace DLS.Simulation
{
	public static class Simulator
	{
		public static SimulationRandom rng = new(1);
		public static PropagationModel Model;
		public static bool Pack;
		internal static bool ForceFull;
		internal static bool UseTables=true, Direct=true, DenseReference, Native=true, Burst=true;
		static SnapshotReference reference;
		internal static EventPlan Plan;
		internal static int ActiveSeed;
		internal static long Revision;
		static bool dirty=true, packed;
		static PropagationModel activeModel;
		static DevPinInstance[] external;
		static SimPin[] mapped;
		static SimChip[] stack;
		static int[] remaining;
		internal static void RestoreViews() => Plan?.RestoreViews();
		internal static bool Prepare(SimChip root)
		{
			if (root == prevRootSimChip && !dirty && Model==activeModel && Pack==packed) return false;
			bool snapshot=Model==PropagationModel.Snapshot;
			bool order=dirty || prevRootSimChip!=root || activeModel!=Model;
			var newReference = snapshot && DenseReference ? new SnapshotReference(root) : null;
			var newPlan = DenseReference ? null : new EventPlan(root,snapshot);
			Plan?.Dispose();
			reference=newReference;
			Plan=newPlan;
			prevRootSimChip=root;
			external=null;
			root.IndexView();
			activeModel=Model;
			packed=Pack;
			dirty=false;
			needsOrderPass |= order;
			if (!snapshot)
			{
				int depth=Depth(root);
				stack=new SimChip[depth];
				remaining=new int[depth];
			}
			return true;
		}

		static int Depth(SimChip c)
		{
			int max=0;
			foreach(var child in c.SubChips) if (!child.IsBuiltin) max=Math.Max(max,Depth(child));
			return max+1;
		}

		public static int RunBatch(SimChip root, DevPinInstance[] inputs, SimAudio audio, int count)
		{
			long start = Stopwatch.GetTimestamp();
			int done = 0;
			while (done < count && done < 256)
			{
				if (simulationFrame == long.MaxValue)
				{
					if (done > 0) break;
					throw new InvalidOperationException("Simulation reached the 64-bit tick limit.");
				}
				RunSimulationStep(root, inputs, audio);
				done++;
				if (Stopwatch.GetTimestamp()-start >= Stopwatch.Frequency/500) break;
			}
			return done;
		}

		static readonly Stopwatch stopwatch = Stopwatch.StartNew();
		public static int stepsPerClockTransition;
		public static long simulationFrame;
		static uint pcg_rngState;
		internal static uint Pcg { get => pcg_rngState; set => pcg_rngState=value; }
		internal static uint InitialPcg;

		// When sim is first built, or whenever modified, it needs to run a less efficient pass in which the traversal order of the chips is determined
		public static bool needsOrderPass;

		// Every n frames the simulation permits some random modifications to traversal order of sequential chips (to randomize outcome of race conditions)
		public static bool canDynamicReorderThisFrame;

		static SimChip prevRootSimChip;
		static double elapsedSecondsOld;
		static double deltaTime;
		static SimAudio audioState;
		internal static ulong NoteHash { get; private set; }

		// Modifications to the sim are made from the main thread, but only applied on the sim thread to avoid conflicts
		static readonly ConcurrentQueue<SimModifyCommand> modificationQueue = new();

		public static void RunSimulationStep(SimChip rootSimChip, DevPinInstance[] inputPins, SimAudio audioState)
		{
			if (simulationFrame==long.MaxValue) throw new InvalidOperationException("64-bit tick limit");
			Simulator.audioState = audioState;
			audioState.InitFrame();
			NoteHash = 0;

			Prepare(rootSimChip);

			InitialPcg = pcg_rngState = (uint)rng.Next();
			canDynamicReorderThisFrame = simulationFrame % 100 == 0;
			simulationFrame++; //

			if (external != inputPins)
			{
				external=inputPins;
				mapped=inputPins.Length==0 ? Array.Empty<SimPin>() : new SimPin[inputPins.Length];
				for(int i=0;i<mapped.Length;i++) mapped[i]=rootSimChip.GetSimPinFromAddress(inputPins[i].Pin.Address);
			}
			for(int i=0;i<mapped.Length;i++)
			{
				var pin=inputPins[i].Pin;
				mapped[i].State=pin.PlayerInputState;
			}

			if (ForceFull) Plan?.Refresh();
			if (reference != null) reference.Tick();
			else if (Model == PropagationModel.Snapshot) Plan.Tick();
			else if (DenseReference || needsOrderPass || canDynamicReorderThisFrame && rootSimChip.Template?.Pure != true)
			{
				StepOrdered(rootSimChip,needsOrderPass);
				if (Plan != null) Plan.AfterOrderPass();
			}
			else Plan.Tick();
			needsOrderPass=false;

			UpdateAudioState();
		}

		public static void UpdateInPausedState()
		{
			if (audioState != null)
			{
				audioState.InitFrame();
				UpdateAudioState();
			}
		}

		static void UpdateAudioState()
		{
			double elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
			if (simulationFrame <= 1) deltaTime = 0;
			else deltaTime = elapsedSeconds - elapsedSecondsOld;
			elapsedSecondsOld = stopwatch.Elapsed.TotalSeconds;
			audioState.NotifyAllNotesRegistered(deltaTime);
		}

		// The stack keeps chip boundaries and partial readiness exactly as in the
		// original depth-first traversal, including the reversed local order.
		static void StepOrdered(SimChip root,bool reorder)
		{
			int top=0;
			stack[0]=root;
			remaining[0]=root.SubChips.Length;
			root.Sim_PropagateInputs();
			while (top>=0)
			{
				var chip=stack[top];
				if (remaining[top]==0)
				{
					if (top>0) chip.Sim_PropagateOutputs();
					top--;
					continue;
				}
				var children=chip.SubChips;
				int i=--remaining[top];
				int pick=i;
				if (reorder) pick=ChooseNextSubChip(children,i+1);
				else if (canDynamicReorderThisFrame && i>0 && !children[i].Sim_IsReady() && RandomBool() &&
					!ChipTypeHelper.IsBusOriginType(children[i-1].ChipType)) pick=i-1;
				if (pick!=i) (children[pick],children[i])=(children[i],children[pick]);
				var next=children[i];
				if (next.IsBuiltin)
				{
					ProcessBuiltinChip(next);
					next.Sim_PropagateOutputs();
				}
				else
				{
					next.Sim_PropagateInputs();
					stack[++top]=next;
					remaining[top]=next.SubChips.Length;
				}
			}
		}

		static int ChooseNextSubChip(SimChip[] subChips, int num)
		{
			bool noSubChipsReady = true;
			bool isNonBusChipRemaining = false;
			int nextSubChipIndex = -1;

			// Step 2) Loop over all subchips not yet processed this frame, and process them if they are ready
			for (int i = 0; i < num; i++)
			{
				SimChip subChip = subChips[i];
				if (subChip.Sim_IsReady())
				{
					noSubChipsReady = false;
					nextSubChipIndex = i;
					break;
				}

				isNonBusChipRemaining |= !ChipTypeHelper.IsBusOriginType(subChip.ChipType);
			}

			// Step 4) if no sub chip is ready to be processed, pick one at random (but save buses for last)
			if (noSubChipsReady)
			{
				nextSubChipIndex = rng.Next(0, num);

				// If processing in random order, save buses for last (since we must know all their inputs to display correctly)
				if (isNonBusChipRemaining)
				{
					for (int i = 0; i < num; i++)
					{
						if (!ChipTypeHelper.IsBusOriginType(subChips[nextSubChipIndex].ChipType)) break;
						nextSubChipIndex = (nextSubChipIndex + 1) % num;
					}
				}
			}

			return nextSubChipIndex;
		}

		public static void UpdateKeyboardInputFromMainThread()
		{
			SimKeyboardHelper.RefreshInputState();
		}

		public static bool RandomBool()
		{
			pcg_rngState = pcg_rngState * 747796405 + 2891336453;
			uint result = ((pcg_rngState >> (int)((pcg_rngState >> 28) + 4)) ^ pcg_rngState) * 277803737;
			result = (result >> 22) ^ result;
			return result < uint.MaxValue / 2;
		}

		internal static void ProcessBuiltinChip(SimChip chip)
		{
			switch (chip.ChipType)
			{
				// ---- Process Built-in chips ----
				case ChipType.Nand:
				{
					uint nandOp = 1 ^ (chip.InputPins[0].State & chip.InputPins[1].State);
					chip.OutputPins[0].State = (ushort)(nandOp & 1);
					break;
				}
				case ChipType.Clock:
				{
					bool high = stepsPerClockTransition != 0 && ((simulationFrame / stepsPerClockTransition) & 1) == 0;
					PinState.Set(ref chip.OutputPins[0].State, high ? PinState.LogicHigh : PinState.LogicLow);
					break;
				}
				case ChipType.Pulse:
				{
					const int pulseDurationIndex = 0;
					const int pulseTicksRemainingIndex = 1;
					const int pulseInputOldIndex = 2;

					uint inputState = chip.InputPins[0].State;
					bool pulseInputHigh = PinState.FirstBitHigh(inputState);
					uint pulseTicksRemaining = chip.PulseDue < 0 ? chip.InternalState[pulseTicksRemainingIndex]
						: (uint)Math.Max(0, chip.PulseDue - simulationFrame);
					chip.InternalState[pulseTicksRemainingIndex] = pulseTicksRemaining;

					if (pulseTicksRemaining == 0)
					{
						bool isRisingEdge = pulseInputHigh && chip.InternalState[pulseInputOldIndex] == 0;
						if (isRisingEdge)
						{
							pulseTicksRemaining = chip.InternalState[pulseDurationIndex];
							chip.InternalState[pulseTicksRemainingIndex] = pulseTicksRemaining;
						}
					}

					chip.PulseDue = pulseTicksRemaining == 0 || simulationFrame > long.MaxValue - pulseTicksRemaining
						? -1 : simulationFrame + pulseTicksRemaining;
					uint outputState = PinState.LogicLow;
					if (pulseTicksRemaining > 0)
					{
						chip.InternalState[1]--;
						outputState = PinState.LogicHigh;
					}
					else if (PinState.GetTristateFlags(inputState) != 0)
					{
						PinState.SetAllDisconnected(ref outputState);
					}

					chip.OutputPins[0].State = outputState;
					chip.InternalState[pulseInputOldIndex] = pulseInputHigh ? 1u : 0;

					break;
				}
				case ChipType.Split_4To1Bit:
				{
					uint inState4Bit = chip.InputPins[0].State;
					chip.OutputPins[0].State = (inState4Bit >> 3) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (inState4Bit >> 2) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (inState4Bit >> 1) & PinState.SingleBitMask;
					chip.OutputPins[3].State = (inState4Bit >> 0) & PinState.SingleBitMask;
					break;
				}
				case ChipType.Merge_1To4Bit:
				{
					uint stateA = chip.InputPins[3].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | stateB << 1 | stateC << 2 | stateD << 3;
					break;
				}
				case ChipType.Merge_1To8Bit:
				{
					uint stateA = chip.InputPins[7].State & PinState.SingleBitMask; // lsb
					uint stateB = chip.InputPins[6].State & PinState.SingleBitMask;
					uint stateC = chip.InputPins[5].State & PinState.SingleBitMask;
					uint stateD = chip.InputPins[4].State & PinState.SingleBitMask;
					uint stateE = chip.InputPins[3].State & PinState.SingleBitMask;
					uint stateF = chip.InputPins[2].State & PinState.SingleBitMask;
					uint stateG = chip.InputPins[1].State & PinState.SingleBitMask;
					uint stateH = chip.InputPins[0].State & PinState.SingleBitMask;
					chip.OutputPins[0].State = stateA | stateB << 1 | stateC << 2 | stateD << 3 | stateE << 4 | stateF << 5 | stateG << 6 | stateH << 7;
					break;
				}
				case ChipType.Merge_4To8Bit:
				{
					SimPin in4A = chip.InputPins[0];
					SimPin in4B = chip.InputPins[1];
					SimPin out8 = chip.OutputPins[0];
					PinState.Set8BitFrom4BitSources(ref out8.State, in4B.State, in4A.State);
					break;
				}
				case ChipType.Split_8To4Bit:
				{
					SimPin in8 = chip.InputPins[0];
					SimPin out4A = chip.OutputPins[0];
					SimPin out4B = chip.OutputPins[1];
					PinState.Set4BitFrom8BitSource(ref out4A.State, in8.State, false);
					PinState.Set4BitFrom8BitSource(ref out4B.State, in8.State, true);
					break;
				}
				case ChipType.Split_8To1Bit:
				{
					uint in8 = chip.InputPins[0].State;
					chip.OutputPins[0].State = (in8 >> 7) & PinState.SingleBitMask;
					chip.OutputPins[1].State = (in8 >> 6) & PinState.SingleBitMask;
					chip.OutputPins[2].State = (in8 >> 5) & PinState.SingleBitMask;
					chip.OutputPins[3].State = (in8 >> 4) & PinState.SingleBitMask;
					chip.OutputPins[4].State = (in8 >> 3) & PinState.SingleBitMask;
					chip.OutputPins[5].State = (in8 >> 2) & PinState.SingleBitMask;
					chip.OutputPins[6].State = (in8 >> 1) & PinState.SingleBitMask;
					chip.OutputPins[7].State = (in8 >> 0) & PinState.SingleBitMask;
					break;
				}
				case ChipType.TriStateBuffer:
				{
					SimPin dataPin = chip.InputPins[0];
					SimPin enablePin = chip.InputPins[1];
					SimPin outputPin = chip.OutputPins[0];

					if (PinState.FirstBitHigh(enablePin.State)) outputPin.State = dataPin.State;
					else PinState.SetAllDisconnected(ref outputPin.State);

					break;
				}
				case ChipType.Key:
				{
					bool isHeld = SimKeyboardHelper.KeyIsHeld((char)chip.InternalState[0]);
					chip.OutputPins[0].State = isHeld ? PinState.LogicHigh : PinState.LogicLow;
					break;
				}
				case ChipType.DisplayRGB:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State;
					uint redPin = chip.InputPins[1].State;
					uint greenPin = chip.InputPins[2].State;
					uint bluePin = chip.InputPins[3].State;
					uint resetPin = chip.InputPins[4].State;
					uint writePin = chip.InputPins[5].State;
					uint refreshPin = chip.InputPins[6].State;
					uint clockPin = chip.InputPins[7].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (PinState.FirstBitHigh(writePin))
						{
							uint addressIndex = (byte)addressPin + addressSpace;
							uint data = (uint)(PinState.GetBitStates(redPin) | (PinState.GetBitStates(greenPin) << 4) | (PinState.GetBitStates(bluePin) << 8));
							chip.InternalState[addressIndex] = data;
						}

						// Copy back-buffer to display buffer
						if (PinState.FirstBitHigh(refreshPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					uint colData = chip.InternalState[(byte)addressPin];
					chip.OutputPins[0].State = (ushort)((colData >> 0) & 0b1111); // red
					chip.OutputPins[1].State = (ushort)((colData >> 4) & 0b1111); // green
					chip.OutputPins[2].State = (ushort)((colData >> 8) & 0b1111); // blue

					break;
				}
				case ChipType.DisplayDot:
				{
					const uint addressSpace = 256;
					uint addressPin = chip.InputPins[0].State;
					uint pixelInputPin = chip.InputPins[1].State;
					uint resetPin = chip.InputPins[2].State;
					uint writePin = chip.InputPins[3].State;
					uint refreshPin = chip.InputPins[4].State;
					uint clockPin = chip.InputPins[5].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					if (isRisingEdge)
					{
						// Clear back buffer
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i + addressSpace] = 0;
							}
						}
						// Write to back-buffer
						else if (PinState.FirstBitHigh(writePin))
						{
							uint addressIndex = (byte)addressPin + addressSpace;
							uint data = PinState.GetBitStates(pixelInputPin);
							chip.InternalState[addressIndex] = data;
						}

						// Copy back-buffer to display buffer
						if (PinState.FirstBitHigh(refreshPin))
						{
							for (int i = 0; i < addressSpace; i++)
							{
								chip.InternalState[i] = chip.InternalState[i + addressSpace];
							}
						}
					}

					// Output current pixel colour
					ushort pixelState = (ushort)chip.InternalState[(byte)addressPin];
					chip.OutputPins[0].State = pixelState;

					break;
				}
				case ChipType.dev_Ram_8Bit:
				{
					int address = (byte)chip.InputPins[0].State;
					uint dataPin = chip.InputPins[1].State;
					uint writeEnablePin = chip.InputPins[2].State;
					uint resetPin = chip.InputPins[3].State;
					uint clockPin = chip.InputPins[4].State;

					// Detect clock rising edge
					bool clockHigh = PinState.FirstBitHigh(clockPin);
					bool isRisingEdge = clockHigh && chip.InternalState[^1] == 0;
					chip.InternalState[^1] = clockHigh ? 1u : 0;

					// Write/Reset on rising edge
					if (isRisingEdge)
					{
						if (PinState.FirstBitHigh(resetPin))
						{
							for (int i = 0; i < 256; i++)
							{
								chip.InternalState[i] = 0;
							}
						}
						else if (PinState.FirstBitHigh(writeEnablePin))
						{
							chip.InternalState[address] = PinState.GetBitStates(dataPin);
						}
					}

					if (chip.LastReadAddress != address || isRisingEdge &&
						(PinState.FirstBitHigh(resetPin) || PinState.FirstBitHigh(writeEnablePin)))
					{
						chip.LastReadAddress = address;
						chip.OutputPins[0].State = (ushort)chip.InternalState[address];
					}

					break;
				}
				case ChipType.Rom_256x16:
				{
					const int ByteMask = 0b11111111;
					uint address = (byte)chip.InputPins[0].State;
					uint data = chip.InternalState[address];
					chip.OutputPins[0].State = (ushort)((data >> 8) & ByteMask);
					chip.OutputPins[1].State = (ushort)(data & ByteMask);
					break;
				}
				case ChipType.Buzzer:
				{
					int freqIndex = (byte)chip.InputPins[0].State;
					int volumeIndex = PinState.GetBitStates(chip.InputPins[1].State);
					NoteHash = (NoteHash * 1099511628211UL) ^ ((ulong)freqIndex << 32) ^ (uint)volumeIndex;
					audioState.RegisterNote(freqIndex, (uint)volumeIndex);
					break;
				}
				// ---- Bus types ----
				default:
				{
					if (ChipTypeHelper.IsBusOriginType(chip.ChipType))
					{
						SimPin inputPin = chip.InputPins[0];
						PinState.Set(ref chip.OutputPins[0].State, inputPin.State);
					}

					break;
				}
			}
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library)
		{
			return BuildSimChip(chipDesc, library, -1, null);
		}

		public static SimChip BuildSimChip(ChipDescription chipDesc, ChipLibrary library, int subChipID, uint[] internalState)
		{
			var def = library.Compiler.Compile(chipDesc, library.TryGetChipDescription(chipDesc.Name ?? "", out var saved) && saved == chipDesc);
			return DefinitionCompiler.Instantiate(def, subChipID, internalState);
		}

		internal static string CacheWarning;

		public static void AddPin(SimChip simChip, int pinID, bool isInputPin, int width)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddPin,
				modifyTarget = simChip,
				simPinToAdd = new SimPin(pinID, isInputPin, simChip, width),
				pinIsInputPin = isInputPin
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemovePin(SimChip simChip, int pinID)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemovePin,
				modifyTarget = simChip,
				removePinID = pinID
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddSubChip(SimChip simChip, ChipDescription desc, ChipLibrary chipLibrary, int subChipID, uint[] subChipInternalData)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddSubchip,
				modifyTarget = simChip,
				chipDesc = desc,
				lib = chipLibrary,
				subChipID = subChipID,
				subChipInternalData = subChipInternalData
			};
			modificationQueue.Enqueue(command);
		}

		public static void AddConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.AddConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveConnection(SimChip simChip, PinAddress source, PinAddress target)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveConnection,
				modifyTarget = simChip,
				sourcePinAddress = source,
				targetPinAddress = target
			};
			modificationQueue.Enqueue(command);
		}

		public static void RemoveSubChip(SimChip simChip, int id)
		{
			SimModifyCommand command = new()
			{
				type = SimModifyCommand.ModificationType.RemoveSubChip,
				modifyTarget = simChip,
				removeSubChipID = id
			};
			modificationQueue.Enqueue(command);
		}

		// Note: this should only be called from the sim thread
		public static void Configure(SimChip chip, uint[] data)
		{
			modificationQueue.Enqueue(new SimModifyCommand { type = SimModifyCommand.ModificationType.Configure,
				modifyTarget = chip, subChipInternalData = data });
		}

		public static void ApplyModifications()
		{
			while (modificationQueue.Count > 0)
			{
				if (modificationQueue.TryDequeue(out SimModifyCommand cmd))
				{
					Revision++;
					if (cmd.type == SimModifyCommand.ModificationType.Configure)
					{
						cmd.modifyTarget.UpdateInternalState(cmd.subChipInternalData);
						Plan?.Refresh();
						continue;
					}
					needsOrderPass = true;
					dirty=true;
					cmd.modifyTarget.Template = null;
					cmd.modifyTarget.Region = null;
					if (cmd.type == SimModifyCommand.ModificationType.AddSubchip)
					{
						SimChip newSubChip = BuildSimChip(cmd.chipDesc, cmd.lib, cmd.subChipID, cmd.subChipInternalData);
						cmd.modifyTarget.AddSubChip(newSubChip);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemoveSubChip)
					{
						cmd.modifyTarget.RemoveSubChip(cmd.removeSubChipID);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.AddConnection)
					{
						cmd.modifyTarget.AddConnection(cmd.sourcePinAddress, cmd.targetPinAddress);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemoveConnection)
					{
						cmd.modifyTarget.RemoveConnection(cmd.sourcePinAddress, cmd.targetPinAddress); //
					}
					else if (cmd.type == SimModifyCommand.ModificationType.AddPin)
					{
						cmd.modifyTarget.AddPin(cmd.simPinToAdd, cmd.pinIsInputPin);
					}
					else if (cmd.type == SimModifyCommand.ModificationType.RemovePin)
					{
						cmd.modifyTarget.RemovePin(cmd.removePinID);
					}
				}
			}
		}

		public static void Reset(int seed = 1)
		{
			ActiveSeed=seed;
			pcg_rngState=0;
			Revision++;
			rng = new SimulationRandom(seed);
			prevRootSimChip = null;
			Plan?.Dispose();
			Plan=null;
			stack=null;
			external=null;
			mapped=null;
			reference=null;
			dirty=true;
			needsOrderPass = true;
			audioState = null;
			simulationFrame = 0;
			modificationQueue?.Clear();
			stopwatch.Restart();
			elapsedSecondsOld = 0;
		}

		struct SimModifyCommand
		{
			public enum ModificationType
			{
				AddSubchip,
				Configure,
				RemoveSubChip,
				AddConnection,
				RemoveConnection,
				AddPin,
				RemovePin
			}

			public ModificationType type;
			public SimChip modifyTarget;
			public ChipDescription chipDesc;
			public ChipLibrary lib;
			public int subChipID;
			public uint[] subChipInternalData;
			public PinAddress sourcePinAddress;
			public PinAddress targetPinAddress;
			public SimPin simPinToAdd;
			public bool pinIsInputPin;
			public int removePinID;
			public int removeSubChipID;
		}
	}
}