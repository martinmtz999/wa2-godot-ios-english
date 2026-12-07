// SPDX-License-Identifier: Apache-2.0
//
// Game controller (gamepad) support for the story, the choices and every menu.
//
// Adapted from arewhyand/white-album-2-mobile-port (Apache-2.0), files script/Wa2RemoteNavigation.cs
// and script/Wa2ControllerSettings.cs: the default button layout (A confirms, B backs out, Start opens
// the menu, R2 skips), the trigger press/release hysteresis, the stick threshold, the repeat timing of
// a held direction and the controller-family name detection. Their focus-light shader, on-screen
// button prompts and remapping page depend on their phone UI and are not used here; this file is a
// smaller implementation on this project's own engine classes (UiMgr.UiQueue, Wa2AdvMain, Wa2TouchAssist).
// Source: https://github.com/arewhyand/white-album-2-mobile-port  (license text: LICENSES/Apache-2.0.txt)
// Upstream NOTICE: "WA2 Godot Porting Code. Copyright 2026 WA2 Godot port contributors. Based on the Apple port by
// galhack and the Godot port by dorakyuraduang." (carried in our NOTICE file too)
// Modified by wa2-godot-ios-english, 2026-12.
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

public partial class Wa2Gamepad : Node
{
	// What each shortcut does, and which pad button triggers it (change the table to remap).
	public enum Act { Confirm, Back, Backlog, Auto, Options, Title, Skip, QuickSave, QuickLoad, SaveMenu, LoadMenu, Up, Down, Left, Right }
	public enum Pad { A, B, X, Y, Start, Select, LB, RB, LT, RT, L3, Up, Down, Left, Right }

	public static readonly Dictionary<Act, Pad> Bindings = new()
	{
		[Act.Confirm] = Pad.A, [Act.Back] = Pad.B, [Act.Backlog] = Pad.Y, [Act.Auto] = Pad.X,
		[Act.Options] = Pad.Start, [Act.Title] = Pad.Select, [Act.Skip] = Pad.RT,
		[Act.SaveMenu] = Pad.LT, [Act.LoadMenu] = Pad.RB,
		[Act.QuickSave] = Pad.LB, [Act.QuickLoad] = Pad.L3,
		[Act.Up] = Pad.Up, [Act.Down] = Pad.Down, [Act.Left] = Pad.Left, [Act.Right] = Pad.Right,
	};

	// Triggers report an axis: press above .70, release below .55 (a pull must not repeat).
	private const float TriggerOn = .70f, TriggerOff = .55f, StickStep = .55f;
	private const double RepeatDelay = .38, RepeatEvery = .11;

	public static Wa2Gamepad Instance { get; private set; }
	/// <summary>The menu button or choice the controller has selected (null while touch/mouse is in use).</summary>
	public static BaseButton Focused => Instance != null && Instance._active ? Instance._focus : null;
	public static bool Active => Instance?._active ?? false;

	private static Wa2EngineMain E => Wa2EngineMain.Engine;
	private bool _active;                       // the last input was a controller
	private BaseButton _focus;
	private Control _scope;                     // menu the focus belongs to
	private readonly HashSet<(int, JoyAxis)> _heldTriggers = new();
	private readonly HashSet<Pad> _down = new();
	private Vector2I _stick;
	private Pad? _repeating;
	private double _repeatTime, _nextRepeat;

	public static void Attach(Wa2EngineMain e)
	{
		Instance = new Wa2Gamepad { Name = "Wa2Gamepad" };
		e.GetTree().Root.CallDeferred(Node.MethodName.AddChild, Instance);
	}

	public override void _Ready() => Input.JoyConnectionChanged += OnJoy;
	public override void _ExitTree() => Input.JoyConnectionChanged -= OnJoy;
	private void OnJoy(long device, bool connected)
	{
		if (connected) return;
		_heldTriggers.RemoveWhere(t => t.Item1 == device);
		if (Input.GetConnectedJoypads().Count == 0) { ReleaseAll(); _active = false; Highlight(null); }
	}

	public override void _Notification(int what)
	{
		if (what == NotificationApplicationFocusOut || what == NotificationApplicationPaused) ReleaseAll();
	}

	// A held trigger/direction must not stay "down" after the app was switched away.
	private void ReleaseAll()
	{
		if (_down.Contains(Pad.RT) && E?.AdvMain != null && Bound(Pad.RT) == Act.Skip) E.AdvMain.OnSkipRelease();
		_down.Clear(); _heldTriggers.Clear(); _stick = Vector2I.Zero; _repeating = null;
	}

	// Adapted from Wa2ControllerSettings.DetectFamily: names for button prompts (not shown yet).
	public static string FamilyOf(string joyName)
	{
		string n = joyName.ToLowerInvariant();
		if (n.Contains("dualsense") || n.Contains("dualshock") || n.Contains("playstation") || n.Contains("sony") || n.Contains("ps4") || n.Contains("ps5")) return "PlayStation";
		if (n.Contains("nintendo") || n.Contains("switch") || n.Contains("joy-con")) return "Switch";
		if (n.Contains("xbox") || n.Contains("x-box") || n.Contains("xinput")) return "Xbox";
		return "Generic";
	}

	// ---- input ---------------------------------------------------------------------------

	public override void _Input(InputEvent ev)
	{
		switch (ev)
		{
			case InputEventJoypadButton jb:
				if (ToPad(jb.ButtonIndex) is Pad p) Press(p, jb.Pressed);
				GetViewport().SetInputAsHandled();   // the pad never reaches Godot's own ui_accept / ui_cancel
				return;
			case InputEventJoypadMotion jm:
				Motion(jm);
				GetViewport().SetInputAsHandled();
				return;
			case InputEventScreenTouch { Pressed: true }:
			case InputEventMouseButton { Pressed: true }:
				if (_active) { _active = false; Highlight(null); }   // touch / mouse takes over again
				return;
		}
	}

	private static Pad? ToPad(JoyButton b) => b switch
	{
		JoyButton.A => Pad.A, JoyButton.B => Pad.B, JoyButton.X => Pad.X, JoyButton.Y => Pad.Y,
		JoyButton.Start => Pad.Start, JoyButton.Back => Pad.Select,
		JoyButton.LeftShoulder => Pad.LB, JoyButton.RightShoulder => Pad.RB, JoyButton.LeftStick => Pad.L3,
		JoyButton.DpadUp => Pad.Up, JoyButton.DpadDown => Pad.Down, JoyButton.DpadLeft => Pad.Left, JoyButton.DpadRight => Pad.Right,
		_ => null,
	};

	private void Motion(InputEventJoypadMotion m)
	{
		if (m.Axis is JoyAxis.TriggerLeft or JoyAxis.TriggerRight)
		{
			var key = ((int)m.Device, m.Axis);
			bool held = _heldTriggers.Contains(key);
			var pad = m.Axis == JoyAxis.TriggerLeft ? Pad.LT : Pad.RT;
			if (!held && m.AxisValue >= TriggerOn) { _heldTriggers.Add(key); Press(pad, true); }
			else if (held && m.AxisValue <= TriggerOff) { _heldTriggers.Remove(key); Press(pad, false); }
			return;
		}
		if (m.Axis is not (JoyAxis.LeftX or JoyAxis.LeftY)) return;
		int step = m.AxisValue > StickStep ? 1 : m.AxisValue < -StickStep ? -1 : 0;
		var old = _stick;
		if (m.Axis == JoyAxis.LeftX) _stick.X = step; else _stick.Y = step;
		if (old.X != _stick.X) StickDir(old.X, _stick.X, Pad.Left, Pad.Right);
		if (old.Y != _stick.Y) StickDir(old.Y, _stick.Y, Pad.Up, Pad.Down);
	}
	private void StickDir(int from, int to, Pad neg, Pad pos)
	{
		if (from != 0) Press(from < 0 ? neg : pos, false);
		if (to != 0) Press(to < 0 ? neg : pos, true);
	}

	private void Press(Pad pad, bool pressed)
	{
		if (E == null) return;
		if (!pressed)
		{
			if (_down.Remove(pad) && Bound(pad) == Act.Skip && StoryUsable()) E.AdvMain.OnSkipRelease();
			if (_repeating == pad) _repeating = null;
			return;
		}
		if (!_down.Add(pad)) return;
		_active = true;
		if (Bound(pad) is not Act act) return;
		Do(act);
		if (act is Act.Up or Act.Down or Act.Left or Act.Right) { _repeating = pad; _repeatTime = 0; _nextRepeat = RepeatDelay; }
	}

	private static Act? Bound(Pad p) { foreach (var kv in Bindings) if (kv.Value == p) return kv.Key; return null; }

	// ---- what the game does ---------------------------------------------------------------

	private static Control Top => E.UiMgr.UiQueue.Count > 0 ? E.UiMgr.UiQueue.Peek() : null;
	private static bool StoryUsable() => E.State == Wa2EngineMain.GameState.GAME && Top == E.UiMgr.AdvMain && E.AdvMain.Visible && !E.VideoPlayer.IsPlaying();
	private static bool Choosing => E.State == Wa2EngineMain.GameState.GAME && Top == E.UiMgr.AdvMain && E.AdvMain.SelectMessageContainer.Visible;

	private void Do(Act act)
	{
		var top = Top;
		// Opening movies / logo: confirm skips, like a click.
		if (E.State is Wa2EngineMain.GameState.LOGO or Wa2EngineMain.GameState.OP)
		{
			if (act is Act.Confirm or Act.Options or Act.Back && E.VideoPlayer.IsPlaying())
			{
				E.HideVideo();
				if (E.State == Wa2EngineMain.GameState.LOGO) E.State = Wa2EngineMain.GameState.OP;
				else E.UiMgr.OpenTitleMenu();
			}
			return;
		}
		if (E.State == Wa2EngineMain.GameState.GAME && top == E.UiMgr.AdvMain) { Story(act); return; }
		if (top == null) return;
		Menu(act, top);
	}

	private void Story(Act act)
	{
		var adv = E.AdvMain;
		if (Choosing)
		{
			if (act is Act.Up or Act.Left) MoveChoice(-1);
			else if (act is Act.Down or Act.Right) MoveChoice(1);
			else if (act == Act.Confirm) { var c = Choice(); if (c != null) Activate(c); }
			else if (act == Act.Options) adv.OnOptionButtonDown();
			return;
		}
		switch (act)
		{
			case Act.Confirm: E.ClickRailTap(); break;                      // a tap: next line / stop Auto or Skip / show the box
			case Act.Back:
				if (!adv.Visible) E.ClickRailTap();                         // B again brings the box back
				else if (StoryUsable()) adv.OnOffButtonDown();              // hide the text box (the PC's right click)
				break;
			case Act.Backlog or Act.Up:
				if (StoryUsable()) adv.OnBackLogButtonDown();
				break;
			case Act.Auto: if (StoryUsable()) adv.OnAutoButtonDown(); break;
			case Act.Options: if (StoryUsable()) adv.OnOptionButtonDown(); break;
			case Act.Title: if (StoryUsable()) E.Back(); break;             // "Return to the title menu?"
			case Act.Skip: if (StoryUsable()) adv.OnSkipPress(); break;     // hold = skip, release = stop
			case Act.QuickSave: if (StoryUsable()) Wa2Quick.QuickSave(E); break;
			case Act.QuickLoad: if (StoryUsable()) Wa2Quick.QuickLoad(E); break;
			case Act.SaveMenu: if (StoryUsable()) adv.OnSaveButtonDown(); break;    // the Save screen (pick a slot)
			case Act.LoadMenu: if (StoryUsable()) adv.OnLoadButtonDown(); break;    // the Load screen
		}
	}

	private void Menu(Act act, Control top)
	{
		bool opening = top is BasePage page && page.AnimationPlayer.IsPlaying();
		if (top is BackLogMenu or NovelBackLogMenu)
		{
			var bar = top is BackLogMenu b ? b.ScrollBar : ((NovelBackLogMenu)top).ScrollBar;
			double jump = Math.Max(5, bar.Page);
			void By(double d) => bar.Value = Mathf.Clamp(bar.Value + d, bar.MinValue, bar.MaxValue);
			if (act == Act.Up) By(-1);
			else if (act == Act.Down) By(1);
			else if (act is Act.QuickSave or Act.Left) By(-jump);          // L1 / left: a page up
			else if (act is Act.LoadMenu or Act.Right) By(jump);           // R1 / right: a page down
			else if (act is Act.Back or Act.Backlog && !opening) E.Back();
			return;
		}
		// Save / Load screen: L1 / R1 turn the page (the tabs 1-10).
		if (top is LoadSaveMenu lsm && act is Act.QuickSave or Act.LoadMenu && !opening)
		{
			int p = Mathf.Clamp(lsm._pageNum + (act == Act.QuickSave ? -1 : 1), 0, lsm.Tabs.GetChildCount() - 1);
			if (p != lsm._pageNum && lsm.Tabs.GetChild(p) is BaseButton tab) { Activate(tab); _focus = null; }
			return;
		}
		switch (act)
		{
			case Act.Up: Move(0, -1, top); break;
			case Act.Down: Move(0, 1, top); break;
			case Act.Left: Move(-1, 0, top); break;
			case Act.Right: Move(1, 0, top); break;
			case Act.Confirm:
				if (opening) break;
				EnsureFocus(top);
				if (_focus != null) Activate(_focus);
				break;
			case Act.Back:
				if (opening) break;
				if (top is UIConfirm c) { if (c.ConfirmMessage.Visible) c.OnCancelBtnDown(); else if (c.TipMessage.Visible) c.Close(); }
				else if (top is TitleMenu t)
				{
					// sub-panels of the title (Special, Digital Novel, Start): their own Back buttons
					foreach (var back in new[] { t.DigitalNovelBackButton, t.SpecialBackButton, t.StartBackButton })
						if (Usable(back, t)) { Activate(back); break; }
				}
				else if (top is BasePage) E.Back();
				else if (top is Wa2Phone) { EnsureFocus(top); if (_focus != null) Activate(_focus); }   // first-run guide: B = OK too
				break;
		}
	}

	// ---- choices -------------------------------------------------------------------------

	private static List<SelectMessage> Choices() =>
		E.AdvMain.SelectMessageContainer.GetChildren().OfType<SelectMessage>().Where(s => s.Visible && !s.Disabled).ToList();
	private SelectMessage Choice()
	{
		var list = Choices();
		if (list.Count == 0) return null;
		return _focus is SelectMessage cur && list.Contains(cur) ? cur : list[0];
	}
	private void MoveChoice(int d)
	{
		var list = Choices();
		if (list.Count == 0) return;
		int i = _focus is SelectMessage cur ? list.IndexOf(cur) : -1;
		i = i < 0 ? 0 : Mathf.Clamp(i + d, 0, list.Count - 1);
		Highlight(list[i]);
		Wa2Quick.Haptic();
	}

	// ---- menu focus ----------------------------------------------------------------------

	// Visible, enabled buttons of the top menu that a finger could press (the touch assist's rule).
	private static List<BaseButton> Buttons(Control top) =>
		Wa2TouchAssist.Candidates().Where(b => Usable(b, top)).ToList();

	private static bool Usable(BaseButton b, Control top)
	{
		if (!GodotObject.IsInstanceValid(b) || b.IsQueuedForDeletion() || b.Disabled || !b.IsVisibleInTree() || !top.IsAncestorOf(b)) return false;
		for (Node n = b; n != null && n != top; n = n.GetParent())
			if (n is CanvasItem ci && ci.Modulate.A < .1f) return false;
		var r = b.GetGlobalRect();
		return r.Size.X > 1 && r.Size.Y > 1;
	}

	private void EnsureFocus(Control top)
	{
		if (_scope != top) { _scope = top; _focus = null; }
		if (_focus != null && Usable(_focus, top)) { Highlight(_focus); return; }
		var list = Buttons(top);
		if (top is UIConfirm ask && list.Contains(ask.ConfirmBtn)) { Highlight(ask.ConfirmBtn); return; }   // Yes first
		// Save / Load: the slots fade in after the page tabs and Exit; start on a slot, not on those.
		if (top is LoadSaveMenu lsm) list = list.Where(b => lsm.DataSlots.IsAncestorOf(b)).ToList();
		if (list.Count == 0) { Highlight(null); return; }
		// reading order: top row first, then left to right (centres within 24 px count as one row)
		Highlight(list.OrderBy(b => Mathf.Round(b.GetGlobalRect().GetCenter().Y / 24f)).ThenBy(b => b.GetGlobalRect().GetCenter().X).First());
	}

	private void Move(int dx, int dy, Control top)
	{
		if (_scope != top || _focus == null || !Usable(_focus, top)) { EnsureFocus(top); return; }
		var from = _focus.GetGlobalRect().GetCenter();
		var dir = new Vector2(dx, dy);
		BaseButton best = null; float bestScore = float.MaxValue;
		foreach (var b in Buttons(top))
		{
			if (b == _focus) continue;
			var d = b.GetGlobalRect().GetCenter() - from;
			float along = d.Dot(dir), across = Mathf.Abs(d.Dot(new Vector2(dir.Y, dir.X)));
			if (along <= 1) continue;                               // not in that direction
			if (across > along * 2.5f && across > 60) continue;     // too far off to the side
			float score = along + across * 2f;
			if (score < bestScore) { bestScore = score; best = b; }
		}
		if (best == null) return;
		Highlight(best);
		Wa2Quick.Haptic();
	}

	private static void Activate(BaseButton b)
	{
		if (!GodotObject.IsInstanceValid(b)) return;
		b.EmitSignal(BaseButton.SignalName.ButtonDown);
		if (b.ToggleMode) b.ButtonPressed = b.ButtonGroup == null ? !b.ButtonPressed : true;
		b.EmitSignal(BaseButton.SignalName.Pressed);
		b.EmitSignal(BaseButton.SignalName.ButtonUp);
	}

	// ---- per frame -----------------------------------------------------------------------

	public override void _Process(double delta)
	{
		if (E == null) return;
		if (_repeating is Pad held)
		{
			_repeatTime += delta;
			if (_repeatTime >= _nextRepeat)
			{
				_nextRepeat = _repeatTime + RepeatEvery;
				if (Bound(held) is Act a) Do(a);
			}
		}
		if (!_active || E.UiMgr.UiQueue.Count == 0) return;
		var top = Top;
		if (Choosing) { if (_focus is not SelectMessage) Highlight(Choice()); return; }
		bool menu = top != E.UiMgr.AdvMain && E.State is not (Wa2EngineMain.GameState.LOGO or Wa2EngineMain.GameState.OP)
			&& top is not (BackLogMenu or NovelBackLogMenu);
		if (menu) EnsureFocus(top);     // menus fade in over several frames: select a button as soon as one can be pressed
		else if (_focus != null) { Highlight(null); _scope = null; }
	}

	private BaseButton _litBtn;                 // the one item that is lit
	private Color _litMod;                       // its modulate before it was lit
	private Texture2D _litTex;                   // its normal texture before the hover texture was put in
	private readonly List<(SelectMessage b, Color m)> _dimmed = new();

	private void Unlight()
	{
		if (GodotObject.IsInstanceValid(_litBtn))
		{
			_litBtn.Modulate = _litMod;
			if (_litTex != null && _litBtn is TextureButton tb) tb.TextureNormal = _litTex;
		}
		_litBtn = null; _litTex = null;
		foreach (var (d, m) in _dimmed) if (GodotObject.IsInstanceValid(d)) d.Modulate = m;
		_dimmed.Clear();
		if (GodotObject.IsInstanceValid(_glow)) _glow.Detach();
	}

	// The selected item is lit the way the game lights a hovered one: its hover texture when it has
	// one, plus a brighter modulate and a soft glow; a selected choice gets brighter and the other
	// choices dim. Nothing moves or resizes.
	private void Highlight(BaseButton b)
	{
		bool valid = b != null && GodotObject.IsInstanceValid(b);
		if (valid && b == _litBtn) { _focus = b; return; }
		Unlight();
		if (!valid) { _focus = null; return; }
		_focus = b; _litBtn = b; _litMod = b.Modulate;
		if (b is SelectMessage)
		{
			b.Modulate = new Color(_litMod.R * 1.6f, _litMod.G * 1.6f, _litMod.B * 1.6f, _litMod.A);
			foreach (var c in b.GetParent().GetChildren())
				if (c is SelectMessage o && o != b && o.Visible)
				{
					_dimmed.Add((o, o.Modulate));
					o.Modulate = new Color(o.Modulate.R * .7f, o.Modulate.G * .7f, o.Modulate.B * .7f, o.Modulate.A);
				}
			return;
		}
		if (b is TextureButton tb && tb.TextureHover != null && tb.TextureHover != tb.TextureNormal) { _litTex = tb.TextureNormal; tb.TextureNormal = tb.TextureHover; }
		b.Modulate = new Color(_litMod.R * 1.35f, _litMod.G * 1.35f, _litMod.B * 1.35f, _litMod.A);
		if (!GodotObject.IsInstanceValid(_glow)) _glow = new Glow();
		_glow.AttachTo(b, E.UiMgr.TitleMenu != null && E.UiMgr.TitleMenu.IsAncestorOf(b));
	}
	private Glow _glow;
	/// <summary>True while the selected item is lit (for tests): brighter than it was, and a glow or a lit choice.</summary>
	public static bool LitOnFocus => Instance != null && Instance._focus != null && Instance._focus == Instance._litBtn &&
		Instance._litBtn.Modulate.R > Instance._litMod.R * 1.1f &&
		(Instance._litBtn is SelectMessage || (GodotObject.IsInstanceValid(Instance._glow) && Instance._glow.GetParent() == Instance._litBtn));

	// A soft additive glow over the selected button (no edges). It is a child of the button, so it
	// follows the button's position, scale and fade without any coordinate maths.
	private partial class Glow : Control
	{
		private static GradientTexture2D _tex;
		private bool _slim;   // title menu: its buttons overlap, so the glow is kept to the label row
		public Glow()
		{
			MouseFilter = MouseFilterEnum.Ignore; ZIndex = 50;
			Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
			_tex ??= new GradientTexture2D
			{
				Width = 256, Height = 128, Fill = GradientTexture2D.FillEnum.Radial,
				FillFrom = new Vector2(.5f, .5f), FillTo = new Vector2(1f, .5f),
				Gradient = new Gradient { Offsets = new[] { 0f, .55f, 1f }, Colors = new[] { new Color(.55f, .92f, 1f, .62f), new Color(.35f, .78f, 1f, .30f), new Color(.2f, .6f, .9f, 0f) } },
			};
		}
		public void AttachTo(Control c, bool slim = false)
		{
			_slim = slim;
			if (GetParent() == c) return;
			Detach();
			c.AddChild(this);
			SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		}
		public void Detach() { if (IsInsideTree() || GetParent() != null) GetParent()?.RemoveChild(this); }
		public override void _Draw()
		{
			var r = new Rect2(Vector2.Zero, Size).Grow(6);
			if (_slim && Size.Y > 28) r = new Rect2(0, (Size.Y - 28) / 2f, Size.X, 28).Grow(6);
			DrawTextureRect(_tex, r, false);
		}
	}
}
