using Godot;
using System;
using System.Collections.Generic;

// Reading stats, kept local in user://stats.json (the phone's own folder, never in the sync folder):
// time read, last opened, lines read and chapter progress for the Introductory Chapter, the Closing
// Chapter and the Coda. Shown in the Stats panel (Options -> OPTION 4 -> Stats / VNDB).
//
// Hooks (all cheap, none can fail the game): InitGame -> Init, _Process in the story -> Tick,
// SetScriptIdx -> OnScene, a new line shown -> OnLine, the script's GoTitle -> OnScriptEnd, app
// pause / quit -> Flush. Replays from the Special menu and the Demo are not counted.
//
// Progress is "scenes seen / scenes in the chapter", read from the game's own read marks in sys.sav
// (512 bytes per scene, set when a line was shown): the Closing Chapter and the Coda have routes, so
// one playthrough never sees every scene; a finished chapter shows "done" instead.
public static class Wa2Stats
{
	public static readonly string[] Keys = { "ic", "cc", "coda" };
	public static readonly string[] Names = { "Introductory Chapter", "Closing Chapter", "Coda" };
	private const double IdleStop = 300;      // stop counting time after 5 minutes without a new line
	private const double SaveEvery = 30;      // seconds of reading between writes

	private static Wa2EngineMain _e;
	private static string _path;
	private static double _seconds, _sinceSave, _idle;
	private static int _lastLine = -1;
	private static string _lastOpened = "", _prevOpened = "", _rate = "", _rateChapter = "", _current;
	private static bool _vndbStarted, _vndbFinished;
	private static readonly Dictionary<string, Chap> _chaps = new();

	private class Chap
	{
		public double Seconds;
		public int Lines;
		public string Started = "", Finished = "";
	}

	// "ic" / "cc" / "coda" for a script name, null for the rest (catch scenes, specials, the replay script).
	// The English patch's split scenes ("2031_3") belong to their base scene's chapter.
	public static string ChapterOf(string script)
	{
		if (script == null || script.Length < 4) return null;
		for (int i = 0; i < 4; i++) if (!char.IsAsciiDigit(script[i])) return null;
		return script[0] switch { '1' => "ic", '2' => "cc", '3' => "coda", _ => null };
	}

	// VNDB rating prompt after the story's end: "" (nothing to ask), "pending", "voted" or "skipped".
	// The chapter whose end raised the prompt ("Closing Chapter"), for the prompt's first line.
	public static string RateChapter => _rateChapter != "" ? _rateChapter : Names[1];
	public static string RateState => _rate;
	public static void SetRateState(string s) { _rate = s; Save(); }

	public static void Init(Wa2EngineMain e)
	{
		_e = e;
		_path = OS.GetUserDataDir().PathJoin("stats.json");
		foreach (var k in Keys) _chaps[k] = new Chap();
		Load();
		// The Introductory Chapter is cleared when system flag 0 is set (TitleMenu.IcCleared, verified on the
		// PC game): show it as done for a player who finished it before this version existed.
		try
		{
			if (e.SysSav != null && e.ReadSysFlag(0) == 1 && _chaps["ic"].Finished == "") _chaps["ic"].Finished = "earlier";
		}
		catch (Exception) { }
		_prevOpened = _lastOpened;   // shown as "last opened": the visit before this one
		_lastOpened = Today();
		Save();
		GD.Print("stats: " + Summary());
	}

	private static string Today() => Time.GetDateStringFromSystem();
	private static string Previous() => _prevOpened != "" ? _prevOpened : Today();

	// Unlink starts over: a later link sends Playing again.
	public static void ResetVndb() { _vndbStarted = false; _vndbFinished = false; if (_rate == "pending") { _rate = ""; _rateChapter = ""; } Save(); }

	private static bool Counting =>
		_e != null && _e.State == Wa2EngineMain.GameState.GAME && _e.ReplayMode == 0 && !_e.DemoMode && _current != null
		&& _e.UiMgr.UiQueue.Count > 0 && _e.UiMgr.UiQueue.Peek() == _e.UiMgr.AdvMain;   // not while a menu or the guide is open

	// Called every frame while in the story.
	public static void Tick(double delta)
	{
		if (!Counting) return;
		if (delta > 0.5) delta = 0.5;                 // a stall is not reading
		_idle += delta;
		if (_idle > IdleStop) return;
		_seconds += delta;
		_chaps[_current].Seconds += delta;
		_sinceSave += delta;
		if (_sinceSave >= SaveEvery) Save();
	}

	// A script was entered (new game, jump, load). The first time a chapter's scene appears it counts as started.
	public static void OnScene(string script)
	{
		if (_e == null || _e.ReplayMode != 0 || _e.DemoMode) return;
		string k = ChapterOf(script);
		if (k == null && script != null && script.StartsWith("catch", StringComparison.OrdinalIgnoreCase)) return;   // inside a chapter
		// Playing on into a later chapter means the earlier one ended (the Introductory Chapter does not always go through the title).
		if (_current != null && k != null && Array.IndexOf(Keys, k) > Array.IndexOf(Keys, _current)) FinishChapter(_current);
		_current = k;
		if (k == null) return;
		var c = _chaps[k];
		bool save = false;
		if (c.Started == "") { c.Started = Today(); save = true; }
		if (!_vndbStarted && Wa2Vndb.Linked)
		{
			_vndbStarted = true;      // sent once, and only to a linked list
			save = true;
			Wa2Vndb.OnChapterStart();
		}
		if (save) Save();
	}

	// A line was shown to the player.
	// key = scene * 4096 + line: the same line shown again (text box hidden and back) is one line.
	public static void OnLine(int key)
	{
		if (!Counting || key == _lastLine) return;
		_lastLine = key;
		_idle = 0;
		_chaps[_current].Lines++;
	}

	// The script ended with GoTitle: the chapter it was in is finished (any route's end).
	public static void OnScriptEnd()
	{
		if (_e == null || _e.ReplayMode != 0 || _e.DemoMode || _current == null) return;
		FinishChapter(_current);
	}

	private static void FinishChapter(string key)
	{
		var c = _chaps[key];
		if (c.Finished == "" || c.Finished == "earlier") c.Finished = Today();
		// VNDB lists the whole game as one entry: it is Finished when the Closing Chapter (or the Coda) ends.
		bool endsTheStory = key == "cc" || key == "coda";
		if (endsTheStory && Wa2Vndb.Linked && !_vndbFinished)
		{
			_vndbFinished = true;
			if (_rate == "") { _rate = "pending"; _rateChapter = Names[Array.IndexOf(Keys, key)]; }
			Save();
			Wa2Vndb.OnChapterFinished();
		}
		else Save();
	}

	public static void Flush(bool log = false)
	{
		Save();
		if (log) GD.Print("stats: " + Summary());   // at quit: what the panel will say
	}

	// "5 m", "12 h 40 m", "under 1 m"
	public static string FormatTime(double seconds)
	{
		int m = (int)(seconds / 60);
		if (m < 1) return "under 1 m";
		return m < 60 ? $"{m} m" : $"{m / 60} h {m % 60} m";
	}

	// Scenes of the chapter with at least one read line, and how many scenes it has.
	private static void Progress(string key, out int seen, out int total)
	{
		seen = 0; total = 0;
		string[] list = Wa2Def.ScriptList;
		for (int i = 0; i < list.Length; i++)
		{
			if (ChapterOf(list[i]) != key) continue;
			total++;
			if (_e?.SysSav == null) continue;
			_e.SysSav.Seek((ulong)i * 512);
			foreach (byte b in _e.SysSav.GetBuffer(512)) if (b != 0) { seen++; break; }
		}
	}

	private static int Percent(string key)
	{
		Progress(key, out int seen, out int total);
		return total == 0 ? 0 : seen * 100 / total;
	}

	// "Read 12 h 40 m · last opened Dec 6 · Introductory Chapter done · Closing Chapter 35%"
	public static string Summary()
	{
		var parts = new List<string> { "Read " + FormatTime(_seconds) };
		if (_lastOpened != "") parts.Add("last opened " + ShortDate(Previous()));
		for (int i = 0; i < Keys.Length; i++)
		{
			var c = _chaps.GetValueOrDefault(Keys[i]);
			if (c == null) continue;
			if (c.Finished != "") parts.Add(Names[i] + " done");
			else if (c.Started != "") parts.Add($"{Names[i]} {Percent(Keys[i])}%");
		}
		return string.Join(" · ", parts);
	}

	// Stats page rows: one value per row; chapters give text plus a 0-100 bar fill (-1 = no bar).
	public static string TimeText => FormatTime(_seconds);
	public static string LastOpenedText => ShortDate(Previous());
	public static string LinesText
	{
		get { int n = 0; foreach (var c in _chaps.Values) n += c.Lines; return n.ToString("N0"); }
	}
	public static (string text, int fill) ChapterRow(int i)
	{
		var c = _chaps.GetValueOrDefault(Keys[i]);
		if (c == null || c.Started == "" && c.Finished == "") return ("Not started", -1);
		string time = c.Seconds >= 60 ? ", " + FormatTime(c.Seconds) : "";
		if (c.Finished != "") return ("Done" + (c.Finished == "earlier" ? "" : ", " + ShortDate(c.Finished)) + time, 100);
		int p = Percent(Keys[i]);
		return (p + "%" + time, p);
	}
	// One line per fact for the panel.
	public static List<string> PanelLines()
	{
		var l = new List<string> { "Read " + FormatTime(_seconds), "Last opened " + ShortDate(Previous()) };
		for (int i = 0; i < Keys.Length; i++)
		{
			var c = _chaps.GetValueOrDefault(Keys[i]);
			if (c == null || c.Started == "" && c.Finished == "") continue;
			string time = c.Seconds >= 60 ? "  (" + FormatTime(c.Seconds) + ")" : "";
			if (c.Finished != "") l.Add($"{Names[i]}: done" + (c.Finished == "earlier" ? "" : " " + ShortDate(c.Finished)) + time);
			else l.Add($"{Names[i]}: {Percent(Keys[i])}%" + time);
		}
		return l;
	}

	private static readonly string[] Months = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
	private static string ShortDate(string iso)
	{
		var p = iso.Split('-');
		if (p.Length != 3 || !int.TryParse(p[1], out int m) || !int.TryParse(p[2], out int d) || m < 1 || m > 12) return iso;
		return $"{Months[m - 1]} {d}";
	}

	// ---- file ----
	private static void Load()
	{
		try
		{
			if (!FileAccess.FileExists(_path)) return;
			var v = Json.ParseString(FileAccess.GetFileAsString(_path));
			if (v.VariantType != Variant.Type.Dictionary) return;
			var d = v.AsGodotDictionary();
			_seconds = d.ContainsKey("seconds") ? d["seconds"].AsDouble() : 0;
			_lastOpened = d.ContainsKey("last_opened") ? d["last_opened"].AsString() : "";
			_rate = d.ContainsKey("rate") ? d["rate"].AsString() : "";
			_rateChapter = d.ContainsKey("rate_chapter") ? d["rate_chapter"].AsString() : "";
			_vndbStarted = d.ContainsKey("vndb_started") && d["vndb_started"].AsBool();
			_vndbFinished = d.ContainsKey("vndb_finished") && d["vndb_finished"].AsBool();
			if (!d.ContainsKey("chapters")) return;
			var ch = d["chapters"].AsGodotDictionary();
			foreach (var k in Keys)
			{
				if (!ch.ContainsKey(k)) continue;
				var cd = ch[k].AsGodotDictionary();
				var c = _chaps[k];
				c.Seconds = cd.ContainsKey("seconds") ? cd["seconds"].AsDouble() : 0;
				c.Lines = cd.ContainsKey("lines") ? cd["lines"].AsInt32() : 0;
				c.Started = cd.ContainsKey("started") ? cd["started"].AsString() : "";
				c.Finished = cd.ContainsKey("finished") ? cd["finished"].AsString() : "";
			}
		}
		catch (Exception ex) { GD.Print("stats: could not read stats.json: " + ex.Message); }
	}

	private static void Save()
	{
		if (_path == null) return;
		_sinceSave = 0;
		try
		{
			var ch = new Godot.Collections.Dictionary();
			foreach (var k in Keys)
			{
				var c = _chaps[k];
				Progress(k, out int seen, out int total);
				ch[k] = new Godot.Collections.Dictionary
				{
					{ "seconds", Math.Round(c.Seconds, 1) }, { "lines", c.Lines }, { "seen", seen }, { "total", total },
					{ "started", c.Started }, { "finished", c.Finished },
				};
			}
			var d = new Godot.Collections.Dictionary
			{
				{ "seconds", Math.Round(_seconds, 1) }, { "last_opened", _lastOpened }, { "rate", _rate }, { "rate_chapter", _rateChapter },
				{ "vndb_started", _vndbStarted }, { "vndb_finished", _vndbFinished }, { "chapters", ch },
			};
			using var f = FileAccess.Open(_path + ".part", FileAccess.ModeFlags.Write);
			if (f == null) return;
			f.StoreString(Json.Stringify(d, "\t"));
			f.Close();
			DirAccess.RenameAbsolute(_path + ".part", _path);
		}
		catch (Exception ex) { GD.Print("stats: could not write stats.json: " + ex.Message); }
	}
}
