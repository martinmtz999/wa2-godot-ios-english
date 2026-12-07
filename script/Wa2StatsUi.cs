using Godot;
using System;
using System.Collections.Generic;
using System.Text;

// Shared pieces of the Stats / VNDB screens, all from the game's own look: the button sheet stats_ui.png
// (tools/make-stats-ui.py: normal cell at x 0, lit cell at x 270, rows 40 px apart, in the order of Sheet),
// the game's lettering (Wa2Label with the dialogue font) and the confirm box art.
public static class Wa2StatsUi
{
	public static readonly Color Ink = new(0.86f, 0.98f, 1f);        // the lit text colour of the Options buttons
	public static readonly Color Dim = new(0.62f, 0.82f, 0.88f);

	private static readonly (string name, int w)[] Sheet =
	{
		("1", 44), ("2", 44), ("3", 44), ("4", 44), ("5", 44), ("6", 44), ("7", 44), ("8", 44), ("9", 44), ("10", 44),
		("notnow", 160), ("cancel", 160), ("ok", 160), ("link", 256), ("unlink", 256), ("back", 160), ("field", 256),
	};

	public static bool ArtReady => ResourceLoader.Exists("res://assets/grp/stats_ui.png") && ResourceLoader.Exists("res://assets/grp/stats_page.png");
	public static Texture2D Tex(string file) => GD.Load<Texture2D>("res://assets/grp/" + file);

	private static AudioStream Click => Wa2EngineMain.Engine?.UiMgr?.OptionsMenu?.PageVoiceYesBtn?.ClickStream;

	public static int Width(string name) => Sheet[IndexOf(name)].w;
	private static int IndexOf(string name)
	{
		for (int i = 0; i < Sheet.Length; i++) if (Sheet[i].name == name) return i;
		throw new ArgumentException(name);
	}

	// A snowflake button from the sheet (38 px high), top-left at pos.
	public static Wa2Button Button(string name, Vector2 pos)
	{
		int i = IndexOf(name), w = Sheet[i].w;
		var sheet = Tex("stats_ui.png");
		AtlasTexture Cell(int x) => new() { Atlas = sheet, Region = new Rect2(x, i * 40, w, 38) };
		return new Wa2Button
		{
			Name = name, ClickStream = Click, IgnoreTextureSize = true, StretchMode = TextureButton.StretchModeEnum.Scale,
			Position = pos, Size = new Vector2(w, 38), FocusMode = Control.FocusModeEnum.None,
			TextureNormal = Cell(0), TextureHover = Cell(270), TexturePressed = Cell(270),
		};
	}

	// The small-caps face of the Options buttons (Cinzel, bold), for values that sit in a button cell.
	private static Font _font;
	public static Font Face
	{
		get
		{
			if (_font != null) return _font;
			if (!ResourceLoader.Exists("res://assets/grp/stats_font.ttf")) return null;
			var fv = new FontVariation { BaseFont = GD.Load<Font>("res://assets/grp/stats_font.ttf") };
			fv.VariationOpentype = new Godot.Collections.Dictionary { { TextServerManager.GetPrimaryInterface().NameToTag("wght"), 700 } };
			return _font = fv;
		}
	}

	// A value centred in a button cell (the cell's top-left and width; 38 px high), like the baked words on the Options buttons.
	public static Label Value(Node parent, string text, Vector2 cell, float width, int size = 18)
	{
		var l = new Label
		{
			Text = text, Position = cell, Size = new Vector2(width, 38), MouseFilter = Control.MouseFilterEnum.Ignore,
			HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
		};
		if (Face != null) l.AddThemeFontOverride("font", Face);
		l.AddThemeFontSizeOverride("font_size", size);
		l.AddThemeColorOverride("font_color", Ink);
		l.AddThemeColorOverride("font_outline_color", new Color(0, 0.1f, 0.14f, 0.9f));
		l.AddThemeConstantOverride("outline_size", 3);
		parent.AddChild(l);
		return l;
	}
	// Game lettering centred on cx; cy is the middle of the letters.
	public static Wa2Label Text(Node parent, string s, float cx, float cy, int size, Color col)
	{
		s = Ascii(s);
		float w = s.Length * size / 2f;                      // half-width letters advance size/2
		var l = new Wa2Label
		{
			FontSize = size, MaxChars = Math.Max(s.Length, 4), MaxLines = 1, Color = col, Shadow = true,
			FontTexture = Wa2EngineMain.Engine?.AdvMain?.TextLabel?.FontTexture,
			Position = new Vector2(Mathf.Round(cx - w / 2), Mathf.Round(cy - size / 2f)),
		};
		parent.AddChild(l);
		l.SetText(s);
		return l;
	}

	// The game's letters have no glyphs for most non-English characters (a VNDB name can have any).
	public static string Ascii(string s)
	{
		var sb = new StringBuilder();
		foreach (char c in s ?? "") sb.Append(c >= ' ' && c < 127 ? c : '?');
		return sb.ToString();
	}
}