using Godot;
using System;
using System.Linq;
using System.Threading.Tasks;

// Headless controller check. Run with a scratch XDG_DATA_HOME:
//   godot --headless --audio-driver Dummy --path . -- --start=2003 --skip-to=125 --gamepad-test
// It injects InputEventJoypadButton / InputEventJoypadMotion events (what iOS delivers for a
// MFi / Xbox / DualSense pad) and asserts what the game did. Prints "gamepad-test: PASS|FAIL name".
// Exit code 0 only when every check passed.
public partial class Wa2GamepadTest : Node
{
	public static readonly bool Enabled = OS.GetCmdlineUserArgs().Any(a => a.StartsWith("--gamepad-test"));
	private static readonly bool TitleMode = OS.GetCmdlineUserArgs().Contains("--gamepad-test=title");
	private int _fails, _checks;
	private Wa2EngineMain E => Wa2EngineMain.Engine;
	private Control Top => E.UiMgr.UiQueue.Count > 0 ? E.UiMgr.UiQueue.Peek() : null;

	public static void Attach(Wa2EngineMain e)
	{
		if (!Enabled) return;
		var t = new Wa2GamepadTest { Name = "Wa2GamepadTest" };
		e.GetTree().Root.CallDeferred(Node.MethodName.AddChild, t);
	}

	public override void _Ready() => _ = Run();

	private static void Joy(JoyButton b, bool pressed) =>
		Input.ParseInputEvent(new InputEventJoypadButton { Device = 0, ButtonIndex = b, Pressed = pressed });
	private static void Axis(JoyAxis a, float v) =>
		Input.ParseInputEvent(new InputEventJoypadMotion { Device = 0, Axis = a, AxisValue = v });
	private async Task Tap(JoyButton b)
	{
		Joy(b, true);
		await Sleep(0.08);
		Joy(b, false);
		await Sleep(0.15);
	}
	private async Task Sleep(double s) =>
		await ToSignal(GetTree().CreateTimer(s), SceneTreeTimer.SignalName.Timeout);
	private async Task<bool> Until(Func<bool> cond, double timeout = 3)
	{
		for (double t = 0; t < timeout; t += 0.05)
		{
			if (cond()) return true;
			await Sleep(0.05);
		}
		return cond();
	}
	private void Check(string name, bool ok, string detail = "")
	{
		_checks++;
		if (!ok) _fails++;
		GD.Print($"gamepad-test: {(ok ? "PASS" : "FAIL")} {name} {detail}");
	}
	// `--gamepad-shots=DIR` (needs a real renderer, e.g. Xvfb): save a viewport PNG at the main moments.
	private static readonly string ShotDir = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("--gamepad-shots="))?["--gamepad-shots=".Length..];
	private async Task Shot(string name)
	{
		if (ShotDir == null) return;
		await Sleep(0.35);   // a few frames, so the selection frame is drawn
		DirAccess.MakeDirRecursiveAbsolute(ShotDir);
		E.GetViewport().GetTexture().GetImage().SavePng(ShotDir.PathJoin(name + ".png"));
		GD.Print("gamepad-test: shot " + name);
	}
	private bool AtStory => E.State == Wa2EngineMain.GameState.GAME && Top == E.UiMgr.AdvMain;

	private async Task Run()
	{
		try { if (TitleMode) await TitleBody(); else await Body(); }
		catch (Exception ex) { _fails++; GD.Print("gamepad-test: FAIL exception " + ex); }
		GD.Print($"gamepad-test: {(_fails == 0 ? "ALL PASS" : "FAILED")} ({_checks - _fails}/{_checks})");
		GetTree().Quit(_fails == 0 ? 0 : 1);
	}

	private async Task Body()
	{
		// 0. A fresh install shows the first-run guide over the story: A must dismiss it.
		await Until(() => E != null && E.State == Wa2EngineMain.GameState.GAME && Top is Wa2Phone, 120);
		if (Top is Wa2Phone guide)
		{
			await Sleep(0.5);
			await Tap(JoyButton.A);
			bool gone = await Until(() => Top is not Wa2Phone, 3);
			Check("A dismisses the first-run guide", gone, $"top={Top?.Name}");
			if (!gone)   // not under test: let the rest of the run go on
				foreach (var n in guide.FindChildren("*", "BaseButton", true, false)) ((BaseButton)n).EmitSignal(BaseButton.SignalName.Pressed);
		}
		// Boot: wait for the story, and for --skip-to to finish (Skip stops, a line waits for a click).
		if (!await Until(() => E != null && AtStory && !E.SkipMode && E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 120))
		{ Check("boot: story reached", false, $"state={E?.State} top={Top?.Name}"); return; }
		await Sleep(0.5);
		E.Prefs.SetConfig("msg_cut_optin", 1);   // let Skip run over unread lines

		// 1. A advances the text.
		int idx = E.CurMessageIdx;
		await Tap(JoyButton.A);
		Check("A advances the text", await Until(() => E.CurMessageIdx != idx || E.AdvMain.State != Wa2AdvMain.AdvState.WAIT_CLICK), $"idx {idx}->{E.CurMessageIdx}");
		await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 15);

		// 2. Y opens the backlog; B closes it.
		await Tap(JoyButton.Y);
		bool blog = await Until(() => Top is BackLogMenu or NovelBackLogMenu);
		Check("Y opens the backlog", blog, $"top={Top?.Name}");
		await Sleep(0.6);
		await Shot("05-backlog");
		await Tap(JoyButton.DpadDown);   // scrolling must not crash or leave
		await Tap(JoyButton.B);
		Check("B closes the backlog", blog && await Until(() => AtStory, 4), $"top={Top?.Name}");

		// 3. X toggles Auto.
		await Tap(JoyButton.X);
		bool autoOn = await Until(() => E.AutoMode);
		Check("X turns Auto on", autoOn);
		await Tap(JoyButton.X);
		Check("X turns Auto off", autoOn && await Until(() => !E.AutoMode));
		await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 15);

		// 3b. Select asks "Return to the title menu?"; the dialog is driven by the pad too (B = No).
		await Tap(JoyButton.Back);
		bool ask = await Until(() => Top == E.UiMgr.UIConfirm);
		Check("Select opens the return-to-title question", ask, $"top={Top?.Name}");
		if (ask)
		{
			Check("the question has a controller-selected button", await Until(() => Wa2Gamepad.Focused != null, 3));
			await Tap(JoyButton.B);
			Check("B answers No and returns to the story", await Until(() => AtStory, 4), $"top={Top?.Name}");
			await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 15);
		}

		// 4. Start opens Options; D-pad moves a visible focus; B closes it.
		await Tap(JoyButton.Start);
		bool opts = await Until(() => Top == E.UiMgr.OptionsMenu);
		Check("Start opens Options", opts, $"top={Top?.Name}");
		bool focus = await Until(() => Wa2Gamepad.Focused != null, 4);
		Check("Options: a button has controller focus", focus);
		Check("Options: the selected item is lit (brighter, with a glow)", Wa2Gamepad.LitOnFocus);
		var first = Wa2Gamepad.Focused;
		if (ShotDir != null) for (int k = 0; k < int.Parse(System.Environment.GetEnvironmentVariable("WA2_OPT_DOWNS") ?? "2"); k++) await Tap(JoyButton.DpadDown);   // shots: put the frame on a setting, not the page tab
		await Shot("07-options");
		string moved = "";
		foreach (var d in new[] { JoyButton.DpadDown, JoyButton.DpadRight, JoyButton.DpadUp, JoyButton.DpadLeft })
		{
			await Tap(d);
			if (Wa2Gamepad.Focused != first && Wa2Gamepad.Focused != null) { moved = d.ToString(); break; }
		}
		Check("Options: D-pad moves focus", moved != "", moved);
		await Tap(JoyButton.B);
		Check("B closes Options", opts && await Until(() => AtStory, 4), $"top={Top?.Name}");
		await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 15);

		// 5. Left stick down also moves a choice/menu focus (stick threshold + release).
		Axis(JoyAxis.LeftY, 0.9f); await Sleep(0.1); Axis(JoyAxis.LeftY, 0f);

		// 6. B hides the text box, A brings it back.
		await Tap(JoyButton.B);
		bool hid = await Until(() => !E.AdvMain.Visible);
		Check("B hides the text box", hid);
		await Tap(JoyButton.A);
		Check("A shows the text box again", hid && await Until(() => E.AdvMain.Visible));
		await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 5);

		// 7. Right trigger held = Skip, release stops it.
		Axis(JoyAxis.TriggerRight, 1f);
		bool skipOn = await Until(() => E.SkipMode);
		Check("Hold R2 skips", skipOn);
		await Sleep(0.5);   // a hold (>0.35 s) stops on release; a quick tap would leave Skip on
		Axis(JoyAxis.TriggerRight, 0f);
		Check("Releasing R2 stops Skip", skipOn && await Until(() => !E.SkipMode));

		// 8. Choices: skip on to the first choice (test-driver shortcut), then pick the 2nd with D-pad + A.
		int picked = -1;
		var box = E.AdvMain.SelectMessageContainer;
		for (int i = 0; i < box.GetChildCount(); i++)
		{
			int k = i;
			((SelectMessage)box.GetChild(i)).ButtonDown += () => picked = k;
		}
		E.SkipMode = true;
		bool choice = await Until(() => box.Visible, 240);
		E.StopSkip();
		Check("reached a choice", choice);
		if (choice)
		{
			await Sleep(0.6);
			await Tap(JoyButton.DpadDown);
			Check("choices: the selected one is lit and the other is dimmed", Wa2Gamepad.LitOnFocus && Wa2Gamepad.Focused == box.GetChild(1) && ((SelectMessage)box.GetChild(0)).Modulate.R < 0.9f, $"lit={Wa2Gamepad.LitOnFocus} first={((SelectMessage)box.GetChild(0)).Modulate.R}");
			await Shot("04-choice");
			await Tap(JoyButton.A);
			Check("D-pad Down + A picks the 2nd choice", await Until(() => picked == 1, 3), $"picked={picked}");
			Check("the choice box closes", await Until(() => !box.Visible, 3));
			await Until(() => E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 20);
			await Sleep(1);
			await Shot("03-story");   // the line after the choice: a normal reading screen
		}

		// 9. Save screen: LT opens it, selection starts on a slot, A saves (empty slot: no question).
		await Until(() => AtStory && !E.AdvMain.SelectMessageContainer.Visible && E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 40);
		await Sleep(0.5);
		string slot0 = E.SavPath + "sav00.sav";
		await Tap(JoyButton.A);   // (make sure we stand on a line; Save needs a stable point)
		await Until(() => AtStory && E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 30);
		Axis(JoyAxis.TriggerLeft, 1f); await Sleep(0.1); Axis(JoyAxis.TriggerLeft, 0f);
		bool saveScreen = await Until(() => Top is LoadSaveMenu, 3);
		Check("L2 opens the Save screen", saveScreen, $"top={Top?.Name}");
		if (saveScreen)
		{
			var lsm = (LoadSaveMenu)Top;
			await Until(() => Wa2Gamepad.Focused != null && lsm.DataSlots.IsAncestorOf(Wa2Gamepad.Focused), 4);
			Check("Save screen: selection starts on a save slot", Wa2Gamepad.Focused != null && lsm.DataSlots.IsAncestorOf(Wa2Gamepad.Focused), Wa2Gamepad.Focused?.Name);
			await Shot("06-save");
			if (ShotDir != null)   // real renderer: only look, do not write a save
			{
				await Tap(JoyButton.B);
				await Until(() => AtStory, 5);
			}
			else
			{
			await Tap(JoyButton.A);
			Check("A on a slot writes the save file", await Until(() => FileAccess.FileExists(slot0), 6), slot0);
			// The headless renderer has no screenshot for the save thumbnail (Wa2GameSav.SaveData then throws and the
			// "File Saved" notice stays up): that is the dummy driver, not the pad. B closes the notice, B the screen.
			Check("the 'File Saved' notice is up", await Until(() => Top == E.UiMgr.UIConfirm, 4), $"top={Top?.Name}");
			await Tap(JoyButton.B);
			Check("B closes the notice", await Until(() => Top is LoadSaveMenu, 3), $"top={Top?.Name}");
			await Tap(JoyButton.B);
			Check("B closes the Save screen", await Until(() => AtStory, 5), $"top={Top?.Name}");
			}
		}

		// 10. Load screen: R1 opens it, selection starts on a slot, L1/R1 turn the page, B closes.
		await Until(() => AtStory && E.AdvMain.State == Wa2AdvMain.AdvState.WAIT_CLICK, 20);
		await Tap(JoyButton.RightShoulder);
		bool loadScreen = await Until(() => Top is LoadSaveMenu, 3);
		Check("R1 opens the Load screen", loadScreen, $"top={Top?.Name}");
		if (loadScreen)
		{
			var lsm = (LoadSaveMenu)Top;
			Check("Load screen: selection starts on a save slot", await Until(() => Wa2Gamepad.Focused != null && lsm.DataSlots.IsAncestorOf(Wa2Gamepad.Focused), 4), Wa2Gamepad.Focused?.Name);
			int page = lsm._pageNum;
			await Sleep(0.5);
			await Tap(JoyButton.RightShoulder);
			Check("R1 turns to the next save page", await Until(() => lsm._pageNum == page + 1, 3), $"page {page}->{lsm._pageNum}");
			await Tap(JoyButton.LeftShoulder);
			Check("L1 turns back", await Until(() => lsm._pageNum == page, 3), $"page={lsm._pageNum}");
			await Tap(JoyButton.B);
			Check("B closes the Load screen", await Until(() => AtStory, 5), $"top={Top?.Name}");
		}
		// Shots run: leave an auto-save (slot 99) behind, so a later title run shows the "Resume?" question.
		if (ShotDir != null && AtStory) { await Sleep(1); E.GameSav.SaveData(Wa2Quick.AutoSlot); GD.Print("gamepad-test: wrote the auto-save"); }
	}

	// Without --start: the title screen, driven by the pad up to a new game.
	private async Task TitleBody()
	{
		bool title = false;
		for (int i = 0; i < 120 && !title; i++)   // movies / logos: A skips them
		{
			bool onTitle = E != null && E.State == Wa2EngineMain.GameState.TITLE;
			title = onTitle && Top == E.UiMgr.TitleMenu;
			if (title) break;
			if (onTitle && Top == E.UiMgr.UIConfirm)   // "Resume?": No
			{
				await Sleep(0.8);
				await Tap(JoyButton.DpadLeft);   // any pad press puts the frame on Yes
				await Shot("02-resume");
				await Tap(JoyButton.B);
			}
			else if (onTitle) await Sleep(0.5);                         // title fading in
			else if (E != null && i % 4 == 3) await Tap(JoyButton.A);   // logo / movie: A skips it
			else await Sleep(0.5);
		}
		Check("reached the title screen", title, $"state={E?.State} top={Top?.Name}");
		if (!title) return;
		// A phone with an auto-save offers "Resume where you left off?" over the title: answer No with B,
		// so the walk gives the same result with a clean or a used user folder.
		await Sleep(1.5);
		if (await Until(() => Top == E.UiMgr.UIConfirm, 3))
		{
			await Sleep(0.5);
			await Tap(JoyButton.B);
			Check("title: B answers No to the resume question", await Until(() => Top == E.UiMgr.TitleMenu, 4), $"top={Top?.Name}");
		}
		await Tap(JoyButton.DpadDown);
		Check("title: a menu button has controller focus", await Until(() => Wa2Gamepad.Focused != null, 5), Wa2Gamepad.Focused?.Name);
		var tm = E.UiMgr.TitleMenu;
		var start = Wa2Gamepad.Focused;
		await Shot("01-title");
		await Tap(JoyButton.DpadDown);
		Check("title: D-pad Down moves to another button", Wa2Gamepad.Focused != null && Wa2Gamepad.Focused != start, $"{start?.Name} -> {Wa2Gamepad.Focused?.Name}");
		for (int i = 0; i < 6 && Wa2Gamepad.Focused != tm.StartButton; i++)   // up to Start (which button was first depends on the saves)
			await Tap(JoyButton.DpadUp);
		Check("title: the D-pad reaches Start", Wa2Gamepad.Focused == tm.StartButton, Wa2Gamepad.Focused?.Name);
		await Tap(JoyButton.A);
		for (int i = 0; i < 60 && E.State != Wa2EngineMain.GameState.GAME; i++)
		{
			if (Wa2Gamepad.Focused != null && i % 4 == 3) GD.Print("gamepad-test: pressing A on " + Wa2Gamepad.Focused.Name + " top=" + Top?.Name);
			if (i % 4 == 3) await Tap(JoyButton.A); else await Sleep(0.5);
		}
		await Sleep(1);
		Check("title: A on Start begins the game (story or first-run guide on top)",
			E.State == Wa2EngineMain.GameState.GAME && (Top == E.UiMgr.AdvMain || Top is Wa2Phone), $"state={E.State} top={Top?.Name}");
	}
}
