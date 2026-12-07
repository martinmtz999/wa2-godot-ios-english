using Godot;
using System;

// Options -> OPTION 4 -> "Stats / VNDB": a page of the game's own Options menu (same frame and tab row,
// boxes READING / CHAPTERS / VNDB, rows with the dotted leaders). tools/make-stats-ui.py bakes the page
// (stats_page.png, same layout as phone_opt.png: rows 38 px apart, first row 32 px below the box top,
// values in the button column from x 456, 511 px wide; the account row has two 256 px cells). The values
// are game lettering over the empty cells; a finished chapter's cell is lit.
public static class Wa2StatsPage
{
	public static int PageIndex = -1;
	private static TextureRect _page;
	private static Control _values;
	private static Wa2Label _details;
	private const int X = 456, W = 511;

	public static void Attach(OptionsMenu m)
	{
		if (!Wa2StatsUi.ArtReady) return;
		_page = new TextureRect
		{
			Name = "StatsPage", Texture = Wa2StatsUi.Tex("stats_page.png"),
			Position = new Vector2(128, 128), Size = new Vector2(1024, 464), Visible = false,
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
		};
		m.PageList.AddChild(_page);
		PageIndex = _page.GetIndex();
		var back = Wa2StatsUi.Button("back", new Vector2(X + W - 160, 389));
		back.ButtonDown += () => m.UpdatePage(Wa2PhoneOptions.PageIndex);
		_page.AddChild(back);
		_page.VisibilityChanged += () => { if (_page.Visible) Rebuild(); };
	}

	public static bool Available => PageIndex >= 0;

	public static void Open()
	{
		var m = Wa2EngineMain.Engine.UiMgr.OptionsMenu;
		if (PageIndex >= 0) m.UpdatePage(PageIndex);
	}

	// After a link / unlink / send.
	public static void Refresh() { if (_page != null && GodotObject.IsInstanceValid(_page) && _page.Visible) Rebuild(); }

	private static void Rebuild()
	{
		_values?.QueueFree();
		_values = new Control { Name = "Values", MouseFilter = Control.MouseFilterEnum.Ignore };
		_page.AddChild(_values);
		float cx = X + W / 2f;
		Value("Time Read", Wa2Stats.TimeText, cx, 32);
		Value("Last Opened", Wa2Stats.LastOpenedText, cx, 70);
		Value("Lines Read", Wa2Stats.LinesText, cx, 108);
		for (int i = 0; i < Wa2Stats.Keys.Length; i++)
		{
			int cy = 174 + i * 38;
			string text = Wa2Stats.ChapterRow(i);
			if (text == "Finished")          // a finished chapter's cell is lit, like a chosen Options button
			{
				_values.AddChild(new TextureRect
				{
					Name = "Lit" + i, MouseFilter = Control.MouseFilterEnum.Ignore, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
					Position = new Vector2(X, cy - 19), Size = new Vector2(W, 38),
					Texture = new AtlasTexture { Atlas = Wa2StatsUi.Tex("stats_page_on.png"), Region = new Rect2(X, cy - 19, W, 38) },
				});
			}			Value(Wa2Stats.Names[i], text, cx, cy);
		}
		bool linked = Wa2Vndb.Linked;
		string who = Wa2StatsUi.Ascii(Wa2Vndb.UserName);
		if (who.Length > 12) who = who[..12];
		Value("Account", linked ? "Linked as " + who : "Not linked", X + 128, 316);
		var btn = Wa2StatsUi.Button(linked ? "unlink" : "link", new Vector2(X + 255, 316 - 19));
		btn.ButtonDown += OnLinkPressed;
		_values.AddChild(btn);
		Value("Sending", !linked ? "Off" : Wa2Vndb.QueueLength > 0 ? Wa2Vndb.QueueLength + " waiting" : "Up to date", cx, 354);
		SetDetails(Wa2Vndb.Note != "" && linked ? Wa2Vndb.Note : linked ? "Chapters you finish update your VNDB list." : "Stays on this device. Link VNDB to update your list.");
	}

	// cx: middle of the cell; the account row has a half-width (256) cell.
	private static void Value(string row, string text, float cx, float cy)
	{
		float w = row == "Account" ? 256 : W;
		Wa2StatsUi.Value(_values, text, new Vector2(cx - w / 2, cy - 19), w).Name = "V " + row;
	}

	private static void SetDetails(string s)
	{
		if (_details == null || !GodotObject.IsInstanceValid(_details))
		{
			_details = new Wa2Label { Position = new Vector2(150, 441), FontSize = 18, Color = new Color(0.72f, 0.8f, 0.84f), MaxChars = 46, MaxLines = 1 };
			_page.AddChild(_details);
		}
		_details.SetText(Wa2StatsUi.Ascii(s));
		_details.QueueRedraw();
	}

	private static void OnLinkPressed()
	{
		if (Wa2Vndb.Linked) { Wa2Vndb.Unlink(); Rebuild(); }
		else Wa2StatsPanel.OpenPaste();
	}
}