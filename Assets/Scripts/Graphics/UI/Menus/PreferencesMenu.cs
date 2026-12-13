using System;
using DLS.Description;
using DLS.Game;
using Seb.Types;
using Seb.Vis;
using Seb.Vis.UI;
using UnityEngine;

namespace DLS.Graphics
{
	public static class PreferencesMenu
	{
		const float entrySpacing = 0.5f;
		const float menuWidth = 46;
		static readonly UIHandle Model = new("SimModel"), Pace = new("SimPace"), Pack = new("Pack64"),
			Steps = new("RequestedSteps"), Seed = new("Seed"), Restart = new("Restart");
		static readonly string[] models = { "SimpleDLS", "Snapshot" };
		static readonly string[] paces = { "Real Time", "Unlimited", "Deterministic" };
		const float verticalOffset = 22;

		public const int DisplayMode_Always = 0;
		public const int DisplayMode_OnHover = 1;
		public const int DisplayMode_TabToggle = 2;

		static readonly string[] PinDisplayOptions =
		{
			"Always",
			"On Hover",
			"Tab to Toggle",
		};

		static readonly string[] GridDisplayOptions =
		{
			"Off",
			"On"
		};

		static readonly string[] SnappingOptions =
		{
			"Hold Ctrl",
			"If Grid Shown",
			"Always"
		};

		static readonly string[] StraightWireOptions =
		{
			"Hold Shift",
			"If Grid Shown",
			"Always"
		};

		static readonly string[] SimulationStatusOptions =
		{
			"Active",
			"Paused"
		};

		static readonly Vector2 entrySize = new(menuWidth, DrawSettings.SelectorWheelHeight);
		public static readonly Vector2 settingFieldSize = new(entrySize.x * .4f, entrySize.y);

		// ---- State ----
		static readonly UIHandle ID_MainPinNames = new("PREFS_MainPinNames");
		static readonly UIHandle ID_ChipPinNames = new("PREFS_ChipPinNames");
		static readonly UIHandle ID_GridDisplay = new("PREFS_GridDisplay");
		static readonly UIHandle ID_Snapping = new("PREFS_Snapping");
		static readonly UIHandle ID_StraightWires = new("PREFS_StraightWires");
		static readonly UIHandle ID_SimStatus = new("PREFS_SimStatus");
		static readonly UIHandle ID_SimFrequencyField = new("PREFS_SimTickTarget");
		static readonly UIHandle ID_ClockSpeedInput = new("PREFS_ClockSpeed");

		static readonly string showGridLabel = "Show grid" + CreateShortcutString("Ctrl+G");
		static readonly string simStatusLabel = "Sim Status" + CreateShortcutString("Ctrl+Space");
		static readonly Func<string, bool> integerInputValidator = ValidateIntegerInput;

		static double simAvgTicksPerSec_delayedRefreshForUI;
		static float lastSimAvgTicksPerSecRefreshTime;
		static float lastSimTickRateSetTime;
		static ProjectDescription originalProjectDesc;
		static string currentSimSpeedString = string.Empty;
		static Color currentSimSpeedStringColour;


		public static void DrawMenu(Project project)
		{
			//HandleKeyboardShortcuts();

			DrawSettings.UIThemeDLS theme = DrawSettings.ActiveUITheme;
			MenuHelper.DrawBackgroundOverlay();
			Draw.ID panelID = UI.ReservePanel();
			UpdateSimSpeedString(project);

			const int inputTextPad = 1;
			const float headerSpacing = 1.5f;
			Color labelCol = Color.white;
			Color headerCol = new(0.46f, 1, 0.54f);
			Vector2 topLeft = UI.Centre + new Vector2(-menuWidth - 1, verticalOffset);
			Vector2 labelPosCurr = topLeft;

			using (UI.BeginBoundsScope(true))
			{
				// ---- Draw settings ----
				DrawHeader("DISPLAY:");
				int mainPinNamesMode = DrawNextWheel("Show I/O pin names", PinDisplayOptions, ID_MainPinNames);
				int chipPinNamesMode = DrawNextWheel("Show chip pin names", PinDisplayOptions, ID_ChipPinNames);
				int gridDisplayMode = DrawNextWheel(showGridLabel, GridDisplayOptions, ID_GridDisplay);
				DrawHeader("EDITING:");
				int snappingMode = DrawNextWheel("Snap to grid", SnappingOptions, ID_Snapping);
				int straightWireMode = DrawNextWheel("Straight wires", StraightWireOptions, ID_StraightWires);

				DrawHeader("EXECUTION");
				var model = (PropagationModel)DrawNextWheel("Propagation", models, Model);
				var pace = (SimulationPace)DrawNextWheel("Pace", paces, Pace);
				bool pack = DrawNextWheel("Experimental Pack64", GridDisplayOptions, Pack) == 1;
				if (project.description.Pace == SimulationPace.Deterministic &&
					UI.Button("Export journal", theme.ButtonTheme, labelPosCurr, entrySize, true, false, Anchor.TopLeft))
					project.ExportReplay();
				labelPosCurr = topLeft + new Vector2(menuWidth + 2, 0);
				DrawHeader("SIMULATION");
				bool pauseSim = MenuHelper.LabeledOptionsWheel(simStatusLabel, labelCol, labelPosCurr, entrySize, ID_SimStatus, SimulationStatusOptions, settingFieldSize.x, true) == 1;
				AddSpacing();
				InputFieldState clockSpeedInputFieldState = MenuHelper.LabeledInputField("Steps per clock tick", labelCol, labelPosCurr, entrySize, ID_ClockSpeedInput, integerInputValidator, settingFieldSize.x, true);
				AddSpacing();
				int targetSimTicksPerSecond = project.targetTicksPerSecond;
				if (pace == SimulationPace.RealTime)
					targetSimTicksPerSecond = ReadNumber("Target TPS", ID_SimFrequencyField, 1);
				int seed = ReadNumber("Seed on restart", Seed, int.MinValue);
				int steps = ReadNumber("Steps per request", Steps, 0);
				bool reset = DrawNextWheel("Restart at tick 0", GridDisplayOptions, Restart) == 1 || model != originalProjectDesc.Propagation;
				// Draw current simulation speed
				Vector2 tickLabelRight = MenuHelper.DrawLabelSectionOfLabelInputPair(labelPosCurr, entrySize, "Current TPS", labelCol * 0.75f, true);
				UI.DrawPanel(tickLabelRight, settingFieldSize, new Color(0.18f, 0.18f, 0.18f), Anchor.CentreRight);
				UI.DrawText(currentSimSpeedString, theme.FontBold, theme.FontSizeRegular, tickLabelRight + new Vector2(inputTextPad - settingFieldSize.x, 0), Anchor.TextCentreLeft, currentSimSpeedStringColour);

				// Draw cancel/confirm buttons
				AddSpacing();
				MenuHelper.DrawText($"{project.TickMicros:F2} us/tick    Lag {project.Lag:F3} s", labelPosCurr, Anchor.TopLeft, labelCol);
				AddSpacing();
				MenuHelper.DrawText($"Tick {Simulation.Simulator.simulationFrame}    Pending {project.PendingSteps}", labelPosCurr, Anchor.TopLeft, labelCol);
				AddSpacing();
				if (reset) MenuHelper.DrawText("Confirm to clear memory and pause at tick 0", labelPosCurr, Anchor.TopLeft, Color.yellow);
				bool run = !reset && pace == SimulationPace.Deterministic && UI.Button("Apply and run N steps", theme.ButtonTheme, labelPosCurr, entrySize, true, false, false, Anchor.TopLeft);
				Vector2 buttonTopLeft = new(topLeft.x, UI.GetCurrentBoundsScope().Bottom - 1);
				MenuHelper.CancelConfirmResult result = MenuHelper.DrawCancelConfirmButtons(buttonTopLeft, 2*menuWidth+2, true);
				if (run) result = MenuHelper.CancelConfirmResult.Confirm;

				// Draw menu background
				Bounds2D menuBounds = UI.GetCurrentBoundsScope();
				MenuHelper.DrawReservedMenuPanel(panelID, menuBounds);

				// ---- Handle changes ----
				int.TryParse(clockSpeedInputFieldState.text, out int clockSpeed);

				if (project.targetTicksPerSecond != targetSimTicksPerSecond || project.simPaused != pauseSim) lastSimTickRateSetTime = Time.time;

				// Assign changes immediately so can see them take effect in background
				project.description.Prefs_MainPinNamesDisplayMode = mainPinNamesMode;
				project.description.Prefs_ChipPinNamesDisplayMode = chipPinNamesMode;
				project.description.Prefs_GridDisplayMode = gridDisplayMode;
				project.description.Prefs_Snapping = snappingMode;
				project.description.Prefs_StraightWires = straightWireMode;

				// Cancel / Confirm
				if (result == MenuHelper.CancelConfirmResult.Cancel)
				{
					// Restore original description
					project.description = originalProjectDesc;
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
				else if (result == MenuHelper.CancelConfirmResult.Confirm)
				{
					project.description.Prefs_SimTargetStepsPerSecond = targetSimTicksPerSecond;
					project.description.Prefs_SimStepsPerClockTick = Math.Max(0, clockSpeed);
					project.description.Prefs_SimPaused = pauseSim && !run;
					project.description.Propagation = model;
					project.description.Pace = pace;
					project.description.ExperimentalPack64 = pack;
					project.description.DeterministicSeed = seed;
					project.description.RequestedSteps = steps;
					if (reset) project.RestartSimulation();
					if (run) project.RequestSteps();
					project.UpdateAndSaveProjectDescription(project.description);
					UIDrawer.SetActiveMenu(UIDrawer.MenuType.None);
				}
			}

			return;

			int ReadNumber(string label, UIHandle id, int min)
			{
				var field = MenuHelper.LabeledInputField(label, labelCol, labelPosCurr, entrySize, id, integerInputValidator, settingFieldSize.x, true);
				AddSpacing();
				int.TryParse(field.text, out int value);
				return Math.Max(min, value);
			}

			int DrawNextWheel(string label, string[] options, UIHandle id)
			{
				int index = MenuHelper.LabeledOptionsWheel(label, labelCol, labelPosCurr, entrySize, id, options, settingFieldSize.x, true);
				AddSpacing();
				return index;
			}

			void DrawHeader(string text)
			{
				AddHeaderSpacing();
				UI.DrawText(text, theme.FontBold, theme.FontSizeRegular, labelPosCurr, Anchor.TextCentreLeft, headerCol);
				AddHeaderSpacing();
			}

			void AddSpacing()
			{
				labelPosCurr.y -= entrySize.y + entrySpacing;
			}

			void AddHeaderSpacing()
			{
				labelPosCurr.y -= headerSpacing;
			}
		}

		public static void OnMenuOpened()
		{
			originalProjectDesc = Project.ActiveProject.description;

			UpdateUIFromDescription();

			simAvgTicksPerSec_delayedRefreshForUI = Project.ActiveProject.simAvgTicksPerSec;
			lastSimAvgTicksPerSecRefreshTime = float.MinValue;
		}

		static void UpdateUIFromDescription()
		{
			// No need to update if not in menu
			if (UIDrawer.ActiveMenu != UIDrawer.MenuType.Preferences) return;

			ProjectDescription projDesc = Project.ActiveProject.description;

			UI.GetWheelSelectorState(Model).index = (int)projDesc.Propagation;
			UI.GetWheelSelectorState(Pace).index = (int)projDesc.Pace;
			UI.GetWheelSelectorState(Pack).index = projDesc.ExperimentalPack64 ? 1 : 0;
			UI.GetWheelSelectorState(Restart).index = 0;
			UI.GetInputFieldState(Steps).SetText(projDesc.RequestedSteps.ToString(), false);
			UI.GetInputFieldState(Seed).SetText(projDesc.DeterministicSeed.ToString(), false);
			UI.GetWheelSelectorState(ID_MainPinNames).index = projDesc.Prefs_MainPinNamesDisplayMode;
			UI.GetWheelSelectorState(ID_ChipPinNames).index = projDesc.Prefs_ChipPinNamesDisplayMode;
			UI.GetWheelSelectorState(ID_GridDisplay).index = projDesc.Prefs_GridDisplayMode;
			UI.GetWheelSelectorState(ID_Snapping).index = projDesc.Prefs_Snapping;
			UI.GetWheelSelectorState(ID_StraightWires).index = projDesc.Prefs_StraightWires;
			UI.GetWheelSelectorState(ID_SimStatus).index = projDesc.Prefs_SimPaused ? 1 : 0;
			// -- Input fields
			UI.GetInputFieldState(ID_SimFrequencyField).SetText(projDesc.Prefs_SimTargetStepsPerSecond + "", false);
			UI.GetInputFieldState(ID_ClockSpeedInput).SetText(projDesc.Prefs_SimStepsPerClockTick + "", false);
		}

		public static void HandleKeyboardShortcuts()
		{
			bool inPrefsMenu = UIDrawer.ActiveMenu == UIDrawer.MenuType.Preferences;
			bool anyChange = false;

			if (KeyboardShortcuts.ToggleGridShortcutTriggered)
			{
				Project.ActiveProject.ToggleGridDisplay();
				anyChange = true;
			}

			if (KeyboardShortcuts.SimPauseToggleShortcutTriggered)
			{
				Project.ActiveProject.description.Prefs_SimPaused = !Project.ActiveProject.description.Prefs_SimPaused;
				anyChange = true;
			}

			if (anyChange)
			{
				if (inPrefsMenu) UpdateUIFromDescription();
				else Project.ActiveProject.SaveCurrentProjectDescription();
			}
		}

		static void UpdateSimSpeedString(Project project)
		{
			// Annoying if sim tick rate value flickers too much, so use slower refresh rate for ui
			// (but if sim target rate has been recently changed, update fast so doesn't feel laggy)
			bool slowModeSimUI = Time.time - lastSimTickRateSetTime > Project.SimulationPerformanceTimeWindowSec;
			const float slowModeRefreshDelay = 0.35f;
			const float fastModeRefreshDelay = 0.05f;
			float refreshDelay = slowModeSimUI ? slowModeRefreshDelay : fastModeRefreshDelay;

			if (Time.time > lastSimAvgTicksPerSecRefreshTime + refreshDelay || Project.ActiveProject.simPaused)
			{
				simAvgTicksPerSec_delayedRefreshForUI = project.simAvgTicksPerSec;
				lastSimAvgTicksPerSecRefreshTime = Time.time;
				currentSimSpeedString = project.simPaused ? "0" : $"{simAvgTicksPerSec_delayedRefreshForUI:0}";
				currentSimSpeedStringColour = GetSimFrequencyErrorCol();
			}
		}

		public static bool ValidateIntegerInput(string s)
		{
			if (string.IsNullOrEmpty(s)) return true;
			if (s.Contains(" ")) return false;
			return int.TryParse(s, out _);
		}

		public static Color GetSimFrequencyErrorCol()
		{
			Color frequencyErrorCol = new(0.3f, 0.92f, 0.32f);

			if (Project.ActiveProject.simPaused)
			{
				frequencyErrorCol = new Color(1, 1, 1, 0.35f);
			}
			else
			{
				if (Project.ActiveProject.description.Pace != SimulationPace.RealTime) return frequencyErrorCol;
				int simFreqError = Mathf.RoundToInt(Project.ActiveProject.targetTicksPerSecond - (float)Project.ActiveProject.simAvgTicksPerSec);
				if (simFreqError > 10) frequencyErrorCol = new Color(0.95f, 0.25f, 0.13f);
				else if (simFreqError > 5) frequencyErrorCol = new Color(1, 0.38f, 0.27f);
				else if (simFreqError > 2) frequencyErrorCol = new Color(1, 0.7f, 0.27f);
			}

			return frequencyErrorCol;
		}

		static string CreateShortcutString(string s) => UI.CreateColouredText("  " +s, new Color(1, 1, 1, 0.3f));
	}
}