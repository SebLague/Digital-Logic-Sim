using Seb.Helpers;
using UnityEngine;

namespace DLS.Simulation
{
	public static class SimKeyboardHelper
	{
		public static readonly KeyCode[] ValidInputKeys =
		{
			KeyCode.A, KeyCode.B, KeyCode.C, KeyCode.D, KeyCode.E, KeyCode.F, KeyCode.G,
			KeyCode.H, KeyCode.I, KeyCode.J, KeyCode.K, KeyCode.L, KeyCode.M, KeyCode.N,
			KeyCode.O, KeyCode.P, KeyCode.Q, KeyCode.R, KeyCode.S, KeyCode.T, KeyCode.U,
			KeyCode.V, KeyCode.W, KeyCode.X, KeyCode.Y, KeyCode.Z,

			KeyCode.Alpha0, KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
			KeyCode.Alpha5, KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9
		};

		internal static ulong Keys;
		static ulong Bit(char key) => key is >= 'A' and <= 'Z' ? 1UL << (key-'A') :
			key is >= '0' and <= '9' ? 1UL << (26+key-'0') : 0;

		public static void RefreshInputState()
		{
			ulong held = 0;
			if (InputHelper.AnyKeyOrMouseHeldThisFrame && !InputHelper.CtrlIsHeld && !InputHelper.ShiftIsHeld && !InputHelper.AltIsHeld)
				foreach (KeyCode key in ValidInputKeys)
					if (InputHelper.IsKeyHeld(key)) held |= Bit(char.ToUpperInvariant((char)key));
			Keys = held;
		}

		public static bool KeyIsHeld(char key) => (Keys & Bit(key)) != 0;
	}
}