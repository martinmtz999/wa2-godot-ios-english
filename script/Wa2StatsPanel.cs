using Godot;
using System;
using System.Text;

// The Stats / VNDB panel (Options -> OPTION 4 -> Stats / VNDB) and the one-time "Rate it?" prompt.
// Same look as the gesture guide (Wa2Phone): the game's own letters via Wa2Label, a cyan ring box.
// Nothing here has been seen on a screen yet (headless build): the logic is Wa2Stats / Wa2Vndb.
public partial class Wa2StatsPanel : Control
{
	private static readonly Color Cyan = new(0.45f, 0.95f, 1f), Dim = new(0.62f, 0.72f, 0.76f), White = new(1, 1, 1);
	private static Wa2StatsPanel _panel;
	private bool _rating;
	private Wa2Label _status, _msg, _linkLabel;
	private LineEdit _edit;
	private Wa2Label _okLabel;
	private Button _okButton;
	private bool _busy;

	public static void Open() => Show(false);

	// After the story's end, once: "Rate WHITE ALBUM2 on VNDB?  1-10 / Not now".
	public static void OpenRating()
	{
		if (Wa2Stats.RateState != "pending" || !Wa2Vndb.Linked) return;
		var e = Wa2EngineMain.Engine;
		if (e == null || e.State != Wa2EngineMain.GameState.TITLE || Wa2Autoplay.Enabled) return;
		Show(true);
	}

	private static void Show(bool rating)
	{
		if (_panel != null) return;
		var e = Wa2EngineMain.Engine;
		_panel = new Wa2StatsPanel { _rating = rating };
		e.AddChild(_panel);
		e.UiMgr.UiQueue.Push(_panel);
		e.StopSkip();
	}

	public override void _Ready()
	{
		Position = Vector2.Zero; Size = new Vector2(1280, 720);
		MouseFilter = MouseFilterEnum.Stop;
		AddChild(new ColorRect { Color = new Color(0, 0, 0, 0.55f), Position = new Vector2(-600, 0), Size = new Vector2(2480, 720), MouseFilter = MouseFilterEnum.Ignore });
		var box = new Panel { Position = new Vector2(170, 46), Size = new Vector2(940, _rating ? 380 : 520), MouseFilter = MouseFilterEnum.Ignore };
		box.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.02f, 0.10f, 0.14f, 0.93f), BorderColor = new Color(Cyan, 0.85f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10, CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
			ShadowColor = new Color(Cyan, 0.25f), ShadowSize = 10,
		});
		AddChild(box);
		if (_rating) BuildRating(); else BuildStats();
	}

	private void BuildStats()
	{
		Text("Reading Stats", 230, 76, 30, Cyan);
		var lines = Wa2Stats.PanelLines();
		for (int i = 0; i < lines.Count && i < 6; i++) Text(lines[i], 250, 126 + i * 34, 24, White);

		Text("VNDB", 230, 340, 26, Cyan);
		_status = Text("", 250, 384, 24, White);
		_linkLabel = Btn("", 770, 384, 26, OnLinkPressed);

		_edit = new LineEdit
		{
			PlaceholderText = "Paste your VNDB token", Secret = true, Visible = false,
			Position = new Vector2(250, 428), Size = new Vector2(520, 40), MaxLength = 200,
		};
		AddChild(_edit);
		_okLabel = Btn("OK", 800, 432, 26, OnOkPressed, out _okButton);
		_okLabel.Visible = false; _okButton.Visible = false;
		_msg = Text("", 250, 474, 20, Dim);
		Btn("Close", 590, 514, 30, Close);
		Refresh(Wa2Vndb.Note);
	}

	private void BuildRating()
	{
		Text("Rate " + Wa2Vndb.VnTitle + " on VNDB?", 230, 80, 30, Cyan);
		Text("1 = awful, 10 = masterpiece", 250, 134, 22, Dim);
		for (int n = 1; n <= 10; n++)
		{
			int v = n;
			Btn(n.ToString(), 250 + (n - 1) * 78, 200, 34, () => { Wa2Vndb.Rate(v); Close(); });
		}
		Btn("Not now", 590, 320, 30, () => { Wa2Vndb.SkipRating(); Close(); });
	}

	private void OnLinkPressed()
	{
		if (_busy) return;
		if (Wa2Vndb.Linked)
		{
			Wa2Vndb.Unlink();
			Refresh("VNDB: unlinked, token deleted");
			return;
		}
		_edit.Visible = true; _okLabel.Visible = true; _okButton.Visible = true;
		_edit.GrabFocus();
		SetMsg("Create a token on vndb.org (My Account, Applications) with list write permission.");
	}

	private void OnOkPressed()
	{
		if (_busy) return;
		string t = _edit.Text;
		_edit.Text = "";
		_busy = true;
		SetMsg("Checking the token...");
		Wa2EngineMain.RunGuarded(async () =>
		{
			string msg = await Wa2Vndb.Link(t);
			_busy = false;
			if (!IsInstanceValid(this)) return;
			Refresh(msg);
		}, "Wa2StatsPanel.Link");
	}

	private void Refresh(string msg)
	{
		bool linked = Wa2Vndb.Linked;
		SetLabel(_status, linked ? "VNDB: linked as " + Ascii(Wa2Vndb.UserName) : "VNDB: not linked");
		SetLabel(_linkLabel, linked ? "Unlink" : "Link");
		if (linked) { _edit.Visible = false; _okLabel.Visible = false; _okButton.Visible = false; }
		SetMsg(msg.StartsWith("VNDB: linked as") ? (Wa2Vndb.QueueLength > 0 ? Wa2Vndb.QueueLength + " update(s) waiting" : "") : msg);
	}

	private void SetMsg(string s) => SetLabel(_msg, Ascii(s));
	private static void SetLabel(Wa2Label l, string s) { l.SetText(s); l.QueueRedraw(); }

	// The game's letters have no glyphs for most non-English characters (a VNDB name can have any).
	private static string Ascii(string s)
	{
		var sb = new StringBuilder();
		foreach (char c in s ?? "") sb.Append(c >= ' ' && c < 127 ? c : '?');
		return sb.ToString();
	}

	private Wa2Label Text(string s, float x, float y, int size, Color col)
	{
		var l = new Wa2Label { Position = new Vector2(x, y), FontSize = size, Color = col, MaxChars = 56, MaxLines = 2 };
		AddChild(l);
		l.SetText(Ascii(s));
		return l;
	}

	private Wa2Label Btn(string s, float x, float y, int size, Action act) => Btn(s, x, y, size, act, out _);
	private Wa2Label Btn(string s, float x, float y, int size, Action act, out Button b)
	{
		var l = Text(s, x, y, size, Cyan);
		b = new Button { Flat = true, Position = new Vector2(x - 14, y - 12), Size = new Vector2(Math.Max(s.Length, 6) * size / 2f + 28, size + 24), FocusMode = FocusModeEnum.None };
		b.AddThemeStyleboxOverride("normal", new StyleBoxEmpty()); b.AddThemeStyleboxOverride("hover", new StyleBoxEmpty());
		b.AddThemeStyleboxOverride("pressed", new StyleBoxEmpty()); b.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
		b.Pressed += () => { Wa2Quick.Haptic(); act(); };
		AddChild(b);
		return l;
	}

	private void Close()
	{
		var e = Wa2EngineMain.Engine;
		if (e.UiMgr.UiQueue.Count > 0 && e.UiMgr.UiQueue.Peek() == this) e.UiMgr.UiQueue.Pop();
		_panel = null;
		QueueFree();
	}
}
