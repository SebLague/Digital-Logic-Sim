using System.Collections.Generic;
using DLS.Description;
using DLS.Simulation;
using System;
using Seb.Types;

namespace DLS.Game
{
	public class DisplayInstance
	{
		public List<DisplayInstance> ChildDisplays;
		public DisplayDescription Desc;
		public ChipType DisplayType;
		public Bounds2D LastDrawBounds;
		internal SimChip Published { get; private set; }

		// Main-thread presentation storage. Reuse it across frames and copy only
		// the front buffer. Never publish a reference to mutable simulator RAM.
		internal void Publish(SimChip owner)
		{
			if (DisplayType == ChipType.Custom)
			{
				var sub = owner?.TryGetSubChipFromID(Desc.SubChipID).chip;
				foreach (var display in ChildDisplays) display.Publish(sub);
				return;
			}
			if (owner == null) { Published = null; return; }
			Published ??= new SimChip(owner.Template.Source, owner.ID, owner.InternalState, Array.Empty<SimChip>());
			for (int i = 0; i < owner.InputPins.Length; i++) Published.InputPins[i].State = owner.InputPins[i].State;
			int count = Math.Min(256, owner.InternalState.Length);
			if (count > 0) Array.Copy(owner.InternalState, Published.InternalState, count);
		}
	}
}