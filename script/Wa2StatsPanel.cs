using Godot;
using System;

// The two small dialogs of the Stats / VNDB feature, in the game's confirm-box look (sys_00100.png stretched
// to its content, snowflake buttons, the dialogue lettering): the token paste box (Stats page -> Link) and the
// one-time "Rate <chapter> on VNDB" prompt. The logic is Wa2Stats / Wa2Vndb; the page is Wa2StatsPage.
public partial class Wa2StatsPanel : Control
{
	private static Wa2StatsPanel _panel;
	private bool _rating, _busy;
	private Control _box;
	private Wa2Label _msg;
	private LineEdit _edit;
	private Control _hint;

	public static void OpenPaste() => Show(false);

	// After the story's end, once: "Rate Closing Chapter on VNDB".
	public static void OpenRating()
	{
		if (Wa2Stats.RateState != "pending" || !Wa2Vndb.Linked) return;
		var e = Wa2EngineMain.Engine;
		if (e == null || e.State != Wa2EngineMain.GameState.TITLE || Wa2Autoplay.Enabled || !Wa2StatsUi.ArtReady) return;
		Show(true);
	}

	private static void Show(bool rating)
	{
		if (_panel != null || !Wa2StatsUi.ArtReady) return;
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
		AddChild(new ColorRect { Color = new Color(0, 0, 0, 0.5f), Position = new Vector2(-600, 0), Size = new Vector2(2480, 720), MouseFilter = MouseFilterEnum.Ignore });
		if (_rating) BuildRating(); else BuildPaste();
	}

	// The confirm box, 544x216 in the game, here stretched to w x h; its visible frame runs from y 13 to h-22
	// and x 22 to w-22, so content is centred on that (not on the picture's edge, which holds the shadow).
	private Control MakeBox(int w, int h)
	{
		var box = new NinePatchRect
		{
			Name = "Box", Texture = Wa2StatsUi.Tex("sys_00100.png"), Size = new Vector2(w, h),
			Position = new Vector2(Mathf.Round(640 - w / 2f), Mathf.Round(360 - h / 2f)), MouseFilter = MouseFilterEnum.Ignore,
			PatchMarginLeft = 60, PatchMarginRight = 60, PatchMarginTop = 40, PatchMarginBottom = 40,
		};
		AddChild(box);
		_box = box;
		return box;
	}

	private void BuildRating()
	{
		const int W = 600, H = 252;
		var box = MakeBox(W, H);
		string name = Wa2Stats.RateChapter;
		Wa2StatsUi.Text(box, "Rate " + name + " on VNDB", W / 2f, 48, 28, new Color(1, 1, 1));
		for (int n = 1; n <= 10; n++)
		{
			int v = n;
			var b = Wa2StatsUi.Button(n.ToString(), new Vector2(44 + (n - 1) * 52, 78));
			b.ButtonDown += () => { Wa2Vndb.Rate(v); Close(); };
			box.AddChild(b);
		}
		Hint(box, "stats_hint_rate.png", W / 2f, 140);
		var no = Wa2StatsUi.Button("notnow", new Vector2((W - 160) / 2, 166));
		no.ButtonDown += () => { Wa2Vndb.SkipRating(); Close(); };
		box.AddChild(no);
	}

	private void BuildPaste()
	{
		const int W = 600, H = 246;
		var box = MakeBox(W, H);
		Wa2StatsUi.Text(box, "Paste your VNDB token", W / 2f, 50, 28, new Color(1, 1, 1));
		Hint(box, "stats_hint_paste.png", W / 2f, 84);
		var hintNode = box.GetChild(box.GetChildCount() - 1);
		_edit = new LineEdit
		{
			Name = "Token", Secret = true, MaxLength = 200, PlaceholderText = "token", Position = new Vector2(80, 104), Size = new Vector2(440, 38),
			Alignment = HorizontalAlignment.Center, Flat = true, SecretCharacter = "\u2022",
			CaretBlink = true, SelectAllOnFocus = false,
		};
		var field = new StyleBoxTexture
		{
			Texture = new AtlasTexture { Atlas = Wa2StatsUi.Tex("stats_ui.png"), Region = new Rect2(0, 16 * 40, 256, 38) },
			TextureMarginLeft = 72, TextureMarginRight = 72, TextureMarginTop = 6, TextureMarginBottom = 6,
			ContentMarginLeft = 40, ContentMarginRight = 40, ContentMarginTop = 4, ContentMarginBottom = 4,
		};
		foreach (var s in new[] { "normal", "focus", "read_only" }) _edit.AddThemeStyleboxOverride(s, field);
		var font = ResourceLoader.Exists("res://assets/grp/stats_font.ttf") ? GD.Load<Font>("res://assets/grp/stats_font.ttf") : null;
		if (font != null) _edit.AddThemeFontOverride("font", font);
		_edit.AddThemeFontSizeOverride("font_size", 22);
		_edit.AddThemeColorOverride("font_color", Wa2StatsUi.Ink);
		_edit.AddThemeColorOverride("font_placeholder_color", new Color(Wa2StatsUi.Dim, 0.55f));
		_edit.AddThemeColorOverride("caret_color", new Color(0.45f, 0.95f, 1f));
		_edit.AddThemeColorOverride("selection_color", new Color(0.1f, 0.5f, 0.6f, 0.6f));
		box.AddChild(_edit);
		_hint = hintNode as Control;                                    // the hint strip; a message takes its place
		_msg = Wa2StatsUi.Text(box, "", W / 2f, 84, 20, Wa2StatsUi.Dim);
		var ok = Wa2StatsUi.Button("ok", new Vector2(W / 2 - 168, 160));
		var cancel = Wa2StatsUi.Button("cancel", new Vector2(W / 2 + 8, 160));
		ok.ButtonDown += OnOkPressed;
		cancel.ButtonDown += Close;
		box.AddChild(ok); box.AddChild(cancel);
		_edit.CallDeferred(Control.MethodName.GrabFocus);
	}

	private static void Hint(Control box, string file, float cx, float cy)
	{
		var tex = Wa2StatsUi.Tex(file);
		if (tex == null) return;
		var sz = tex.GetSize() / (tex.GetWidth() > 700 ? 2f : 1f);     // grp is 1x; guard in case the 2x art is loaded
		box.AddChild(new TextureRect
		{
			Texture = tex, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, Size = sz, MouseFilter = MouseFilterEnum.Ignore,
			Position = new Vector2(Mathf.Round(cx - sz.X / 2), Mathf.Round(cy - sz.Y / 2)),
		});
	}

	private void SetMsg(string s)
	{
		// Wa2Label is redrawn from its text; keep it centred on the box.
		if (s.StartsWith("VNDB: ")) s = char.ToUpper(s[6]) + s[7..];
		if (_hint != null) _hint.Visible = s == "";
		_msg.SetText(Wa2StatsUi.Ascii(s));
		float w = Wa2StatsUi.Ascii(s).Length * 20 / 2f;
		_msg.Position = new Vector2(Mathf.Round(_box.Size.X / 2 - w / 2), _msg.Position.Y);
		_msg.QueueRedraw();
	}

	private void OnOkPressed()
	{
		if (_busy) return;
		string t = _edit.Text;
		if (t.Trim() == "") { SetMsg("Paste the token first."); return; }
		_edit.Text = "";
		_busy = true;
		SetMsg("Checking the token...");
		Wa2EngineMain.RunGuarded(async () =>
		{
			string msg = await Wa2Vndb.Link(t);
			_busy = false;
			if (!IsInstanceValid(this)) return;
			if (Wa2Vndb.Linked) { Close(); return; }
			SetMsg(msg);
		}, "Wa2StatsPanel.Link");
	}

	private void Close()
	{
		var e = Wa2EngineMain.Engine;
		if (e.UiMgr.UiQueue.Count > 0 && e.UiMgr.UiQueue.Peek() == this) e.UiMgr.UiQueue.Pop();
		_panel = null;
		QueueFree();
		Wa2StatsPage.Refresh();
	}
}