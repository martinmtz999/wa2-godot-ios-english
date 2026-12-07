using Godot;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// PC save sync (user, 2026-10-18): the PC runs tools/pcsync/wa2sync.py (port repo). Config: pcsync.cfg in
// the user data folder (iOS: Documents), JSON {"url": "http://<pc>.<tailnet>.ts.net:8770", "lan":
// ["http://192.168.x.y:8770"], "key": "..."}; no file (or a bad one) = sync off, game unaffected.
// At home the PC is reached directly over Wi-Fi (no VPN); the address it reports is remembered, so a
// new one from the router arrives by itself. Otherwise Tailscale (the VPN may be switched on only while
// the game is open, by an iOS Shortcut). Requests are signed (HMAC), the key itself never travels.
// Second transport (2026-12-06): a shared iCloud Drive folder instead of a network. pcsync.cfg
// {"folder": "/path"} (desktop, tests) or, on the iPhone, the folder picked in Options -> OPTION 4
// (Wa2FolderAccess keeps a bookmark); wa2sync.py "folder mode" writes state.json, saves/<sha>.sav and
// progress-pc.bin there and reads progress-phone.bin. A folder wins over a URL; neither = sync off.
// Everything below the transport (merge rules, slots, backups, note) is the same for both.
// When the game starts, returns to the front, or opens the Load screen (and every 5 min, progress only):
//  - progress (sys.sav read marks, CG unlocks, system flags) is merged both ways with a bitwise OR,
//    so neither side loses a flag; only non-zero 256-byte chunks travel ("sparse");
//  - each converted PC save goes to the same slot, unless the slot holds a save made on this phone:
//    that one is kept and the PC one skipped (named once in the note; the quick save silently). A
//    replaced PC copy is backed up to sav/pcsync-backup/ (newest 200); downloads are checked against
//    their SHA-256, written to .part and renamed; the slot is checked again right before writing.
//  - the note waits for the title or the Load screen and closes itself after 3 s.
// Two-way PC-format saves (2026-12-06; folder mode, when the PC's state.json says "pcformat": 1): the PC's own
// save files travel both ways and the game reads/writes them natively (Wa2PcSaveFormat); see SyncTwoWay.
// Godot APIs only (HttpRequest, HashingContext, Json): no native .NET crypto/zlib on iOS.
public partial class Wa2PcSync : Node
{
	private const int SysSize = 0x269480, Chunk = 256;
	private static Wa2PcSync _sync;
	private Wa2EngineMain _e;
	private HttpRequest _http;
	private string _url, _key, _base, _folder = "";
	private readonly List<string> _lan = new();
	private bool _busy, _ranOnce;
	private ulong _lastRunMs;
	private string _pendingNote = "", _lastLogged = "", _lastSentSha = "";
	private double _timer;

	// The "WA2 Sync" folder in the game's own data folder (iPhone: Files > On My iPhone > the game > WA2 Sync). An iPhone
	// Shortcut copies the iCloud folder in and out of it; the game needs no picker, no pcsync.cfg and no bookmark for it.
	private static string AutoPath => OS.GetUserDataDir().PathJoin("WA2 Sync");
	private static bool AutoFolder => DirAccess.DirExistsAbsolute(AutoPath);
	private static Wa2EngineMain _eng;

	public static void Attach(Wa2EngineMain e)
	{
		_eng = e;
		if (_sync != null) return;
		try
		{
			string cfgPath = OS.GetUserDataDir().PathJoin("pcsync.cfg");
			bool hasCfg = FileAccess.FileExists(cfgPath), hasBookmark = Wa2FolderAccess.HasBookmark;
			if (!hasCfg && !hasBookmark && !AutoFolder) { e.BootLog("PcSync: off (no pcsync.cfg, no WA2 Sync folder)"); return; }
			Godot.Collections.Dictionary cfg = null;
			if (hasCfg)
			{
				var v = Json.ParseString(FileAccess.GetFileAsString(cfgPath));
				cfg = v.VariantType == Variant.Type.Dictionary ? v.AsGodotDictionary() : null;
			}
			string folder = cfg != null && cfg.ContainsKey("folder") ? cfg["folder"].AsString() : "";
			bool http = cfg != null && cfg.ContainsKey("url") && cfg.ContainsKey("key");
			if (folder == "" && !http && !hasBookmark && !AutoFolder) { e.BootLog("PcSync: off (pcsync.cfg unreadable)"); return; }
			var s = new Wa2PcSync { _e = e, _folder = folder, Name = "Wa2PcSync" };
				if (cfg != null && cfg.ContainsKey("device")) s._device = CleanName(cfg["device"].AsString());
				s._claimLegacy = cfg != null && cfg.ContainsKey("claim_legacy_phone_files") && cfg["claim_legacy_phone_files"].AsBool();
			if (http)
			{
				s._url = cfg["url"].AsString().TrimEnd('/'); s._key = cfg["key"].AsString();
				if (cfg.ContainsKey("lan")) foreach (var u in cfg["lan"].AsGodotArray()) s._lan.Add(u.AsString().TrimEnd('/'));
				s._http = new HttpRequest { Timeout = 20, UseThreads = true };
				s.AddChild(s._http);
			}
			e.AddChild(s);
			_sync = s;
			e.BootLog("PcSync: on, " + (folder != "" ? "folder " + folder : hasBookmark ? "iCloud folder (picked)" : http ? s._url : "WA2 Sync folder (Shortcut)"));
		}
		catch (Exception ex) { e.BootLog("PcSync: off (" + ex.Message + ")"); }
	}

	// This copy of the game's name in a shared folder with several devices (ports/<name>/). pcsync.cfg "device" wins;
	// else the name kept in pcsync-device.txt; else made once: the computer name (Windows build) or the model (iPhone)
	// plus 4 hex digits, so two copies never share a spot.
	private string _device = "";
	private bool _claimLegacy;         // pcsync.cfg "claim_legacy_phone_files": a desktop copy may take over from-phone/ (tests); the iPhone always may
	private static string CleanName(string n)
	{
		var sb = new System.Text.StringBuilder();
		foreach (char c in n.StripEdges()) sb.Append(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '_');
		return sb.ToString().Trim('.');
	}
	private string Device()
	{
		if (_device != "") return _device;
		string p = OS.GetUserDataDir().PathJoin("pcsync-device.txt");
		string n = FileAccess.FileExists(p) ? CleanName(FileAccess.GetFileAsString(p)) : "";
		if (n == "")
		{
			string host = OS.GetEnvironment("COMPUTERNAME");
			if (host == "") host = OS.GetEnvironment("HOSTNAME");
			if (host == "") host = OS.GetModelName();
			n = CleanName(host == "" ? "device" : host) + "-" + (GD.Randi() % 0x10000).ToString("x4");
			using (var f = FileAccess.Open(p, FileAccess.ModeFlags.Write)) f?.StoreString(n);
		}
		return _device = n;
	}

	// why: "start", "resume", "load", "timer". At most every 15 s, except the first run and the Load screen.
	public static void Request(string why)
	{
		// the WA2 Sync folder can appear after the game started (the Shortcut makes it): look again on Load and resume
		if (_sync == null && _eng != null && (why == "load" || why == "resume") && AutoFolder) Attach(_eng);
		_ = _sync?.Run(why);
	}

	// One line for Options > OPTION 4 > Sync Folder (iPhone).
	public static string StatusLine()
	{
		string where = _sync != null && _sync._folder != "" ? _sync._folder : AutoPath;
		if (!DirAccess.DirExistsAbsolute(where)) return "WA2 Sync folder not found. Run the Shortcut.";
		long t = LastSyncUnix();
		if (t <= 0) return "WA2 Sync folder found. Not synced yet.";
		long ago = (long)Time.GetUnixTimeFromSystem() - t;
		string when = ago < 90 ? "just now" : ago < 5400 ? (ago / 60) + " min ago" : ago < 129600 ? (ago / 3600) + " h ago" : (ago / 86400) + " days ago";
		return "WA2 Sync folder found. Synced " + when + ".";
	}
	private static string LastPath => OS.GetUserDataDir().PathJoin("pcsync-last.txt");
	private static long LastSyncUnix() => FileAccess.FileExists(LastPath) ? FileAccess.GetFileAsString(LastPath).Trim().ToInt() : 0;
	private static void MarkSynced()
	{
		using var f = FileAccess.Open(LastPath, FileAccess.ModeFlags.Write);
		f?.StoreString(((long)Time.GetUnixTimeFromSystem()).ToString());
	}

	public override void _Process(double delta)
	{
		_timer += delta;
		if (_timer > 300) { _timer = 0; Request("timer"); }   // progress to the PC every 5 min while playing
	}

	private async Task Run(string why)
	{
		if (_busy) { if (why == "save") _again = true; return; }     // a save made while a sync runs: once more afterwards
		if (_e.SysSav == null) return;
		if (_ranOnce && why != "load" && why != "save" && Time.GetTicksMsec() - _lastRunMs < 15000) return;
		_busy = true; _ranOnce = true; _lastRunMs = Time.GetTicksMsec();
		IPcTransport t = MakeTransport();
		try
		{
			if (t == null) return;
			// every 5 min: progress only, only when it changed, to the address that worked last time
			if (why == "timer") { if (t.Ready) await SyncProgress(t, true); return; }
			var (state, err) = await t.Connect();
			if (state == null) { Log(err); return; }
			await SyncProgress(t, false);
			await SyncSaves(t, state);
			MarkSynced();
		}
		catch (Exception ex) { Log($"{why}: error {ex.Message}"); }
		finally { t?.End(); _busy = false; ShowNoteIfIdle(); if (_again) { _again = false; Request("save"); } }
	}

	// ---- transports: how the phone reaches the PC's data (same four calls, two ways) ----
	private interface IPcTransport
	{
		bool Ready { get; }                                                        // can progress be sent now without Connect (timer)?
		Task<(Godot.Collections.Dictionary state, string error)> Connect();        // the PC's state, or why not
		Task<(bool ok, string error, byte[] pcSparse)> Exchange(byte[] phoneSparse);  // send our progress, get the PC's (sparse)
		Task<(bool ok, string error, byte[] data)> GetSave(string slot, string portSha);
		Task<byte[]> GetPcSave(string tag);                                        // from-pc/save_<tag>.sav (folder mode), else null
		bool HasPhoneSave(string tag);                                             // from-phone/save_<tag>.sav exists
		bool PutPhoneSave(string tag, byte[] data);                                // ... write it (folder mode)
		bool PutUnreadable(string json);                                           // from-phone/unreadable.json
		void End();
	}

	// A folder wins over a URL. pcsync.cfg "folder" is a plain path (desktop, tests); without it, the
	// folder picked on the iPhone (bookmark), if any.
	private IPcTransport MakeTransport()
	{
		if (_folder != "") return new FolderTransport(this, _folder);
		if (Wa2FolderAccess.HasBookmark) return new FolderTransport(this, null);
		if (AutoFolder) return new FolderTransport(this, AutoPath);
		return _http != null ? new HttpTransport(this) : null;
	}

	private sealed class HttpTransport : IPcTransport
	{
		private readonly Wa2PcSync _s;
		public HttpTransport(Wa2PcSync s) { _s = s; }
		public bool Ready => _s._base != null;
		public async Task<(Godot.Collections.Dictionary, string)> Connect()
		{
			var (state, code) = await _s.FindPc();
			if (state != null) return (state, null);
			_s._base = null;
			return (null, code == 1 ? "PC not found (an address answered, not the sync program)" : $"PC not reachable ({code})");
		}
		public async Task<(bool, string, byte[])> Exchange(byte[] phoneSparse)
		{
			var (ok, code, body) = await _s.Send("/v1/sys", phoneSparse);
			return (ok, code.ToString(), body);
		}
		public async Task<(bool, string, byte[])> GetSave(string slot, string portSha)
		{
			var (ok, code, data) = await _s.Get($"/v1/slot/{slot}");
			return (ok, code.ToString(), data);
		}
		public Task<byte[]> GetPcSave(string tag) => Task.FromResult<byte[]>(null);
		public bool HasPhoneSave(string tag) => false;
		public bool PutPhoneSave(string tag, byte[] data) => false;
		public bool PutUnreadable(string json) => false;
		public void End() { }
	}

	// Files in a shared (iCloud Drive) folder, written by wa2sync.py folder mode: state.json,
	// saves/<port sha>.sav, progress-pc.bin; we write progress-phone.bin. Every write is .part + rename.
	// A file that is only in the cloud ("." + name + ".icloud" placeholder) is requested and waited
	// for, up to 20 s. Only the exact names are read, so iCloud conflict copies ("state 2.json") never count.
	private sealed class FolderTransport : IPcTransport
	{
		private readonly Wa2PcSync _s;
		private readonly string _fixed;            // null = the folder picked on the phone (bookmark)
		private string _root;
		public FolderTransport(Wa2PcSync s, string fixedPath) { _s = s; _fixed = fixedPath; }
		public bool Ready => true;                 // no connection to find: the 5-min progress push needs no Connect
		// Layouts. Single-PC (today's): state.json, from-pc/, saves/, progress-pc.bin at the root; we write from-phone/ and
		// progress-phone.bin. Every device (a pcs/ folder exists): each PC has pcs/<name>/ with the same files
		// (progress.bin), each copy of the game (this one included) has ports/<name>/ with from-port/, progress.bin
		// and unreadable.json. We read every spot (pcs/*, plus the root while it has files) and per slot take the
		// PC copy with the newest date; the PCs settle the rest (wa2sync.py, "Every device").
		private bool _ensured;
		private readonly Dictionary<string, string> _srcOfSlot = new();    // slot -> the spot (dir) its chosen PC copy is in
		private bool NewLayout => DirAccess.DirExistsAbsolute(_root.PathJoin("pcs"));
		private string PortDir => _root.PathJoin("ports").PathJoin(_s.Device());
		private string OutDir => NewLayout ? PortDir.PathJoin("from-port") : _root.PathJoin("from-phone");
		private List<string> Spots()
		{
			var l = new List<string>();
			if (NewLayout)
			{
				var ds = new List<string>(DirAccess.GetDirectoriesAt(_root.PathJoin("pcs")));
				ds.Sort(string.CompareOrdinal);
				foreach (string d in ds) l.Add(_root.PathJoin("pcs").PathJoin(d));
			}
			l.Add(_root);
			return l;
		}
		// first run in the every-device layout: our spot is made; the first copy of the game here also takes over
		// the single-PC files of the phone (from-phone/, progress-phone.bin) by renaming them (no duplicates)
		private void EnsurePort()
		{
			if (!NewLayout) return;
			string mine = PortDir;
			bool had = DirAccess.DirExistsAbsolute(mine);
			DirAccess.MakeDirRecursiveAbsolute(mine.PathJoin("from-port"));
			if (had) return;
			string ports = _root.PathJoin("ports");
			foreach (string d in DirAccess.GetDirectoriesAt(ports)) if (d != _s.Device()) return;
			if (!OS.HasFeature("ios") && !_s._claimLegacy) return;     // the old from-phone/ files are the iPhone's: a Windows port never takes them
			string lf = _root.PathJoin("from-phone");
			if (DirAccess.DirExistsAbsolute(lf))
				foreach (string f in DirAccess.GetFilesAt(lf))
				{
					bool save = f.StartsWith("save_") && f.EndsWith(".sav") && f.Length <= 11 && !f.Contains(' ');
					if (save) DirAccess.RenameAbsolute(lf.PathJoin(f), mine.PathJoin("from-port").PathJoin(f));
					else if (f == "unreadable.json") DirAccess.RenameAbsolute(lf.PathJoin(f), mine.PathJoin(f));
				}
			string pp = _root.PathJoin("progress-phone.bin");
			if (FileAccess.FileExists(pp)) DirAccess.RenameAbsolute(pp, mine.PathJoin("progress.bin"));
		}
		// The Shortcut brings the iCloud folder pcs/ in as ONE file, pcs.zip (a zip keeps the folders; Shortcuts alone flatten
		// them). Unpack it into pcs/ (the old copy goes), then delete the zip. A half-written zip does not open: left alone.
		private static void UnpackPcsZip(string root)
		{
			string zip = root.PathJoin("pcs.zip");
			if (!FileAccess.FileExists(zip)) return;
			var z = new ZipReader();
			if (z.Open(zip) != Error.Ok) { GD.Print("pcsync: pcs.zip not readable yet"); return; }
			string tmp = root.PathJoin("pcs.new");
			try
			{
				ClearTree(tmp);
				DirAccess.MakeDirRecursiveAbsolute(tmp);
				foreach (string raw in z.GetFiles())
				{
					string n = raw.Replace("\\", "/");
					if (n.StartsWith("pcs/")) n = n.Substring(4);
					if (n == "" || n.StartsWith("/") || n.Contains("..")) continue;
					if (n.EndsWith("/")) { DirAccess.MakeDirRecursiveAbsolute(tmp.PathJoin(n)); continue; }
					DirAccess.MakeDirRecursiveAbsolute(tmp.PathJoin(n).GetBaseDir());
					using var f = FileAccess.Open(tmp.PathJoin(n), FileAccess.ModeFlags.Write);
					if (f == null) throw new Exception("cannot write " + n);
					f.StoreBuffer(z.ReadFile(raw));
				}
				z.Close();
				ClearTree(root.PathJoin("pcs"));
				if (DirAccess.RenameAbsolute(tmp, root.PathJoin("pcs")) != Error.Ok) throw new Exception("rename failed");
				DirAccess.RemoveAbsolute(zip);
				GD.Print("pcsync: unpacked pcs.zip");
			}
			catch (Exception ex) { z.Close(); ClearTree(tmp); GD.Print("pcsync: pcs.zip unpack failed: " + ex.Message); }
		}
		// the game's own temp or replaced copy only (pcs.new, pcs inside the sync folder)
		private static void ClearTree(string dir)
		{
			if (!DirAccess.DirExistsAbsolute(dir)) return;
			foreach (string f in DirAccess.GetFilesAt(dir)) DirAccess.RemoveAbsolute(dir.PathJoin(f));
			foreach (string d in DirAccess.GetDirectoriesAt(dir)) ClearTree(dir.PathJoin(d));
			DirAccess.RemoveAbsolute(dir);
		}
		private bool Open()
		{
			_root ??= _fixed ?? Wa2FolderAccess.Begin();
			if (_root != null && DirAccess.DirExistsAbsolute(_root))
			{
				UnpackPcsZip(_root);
				if (!_ensured) { _ensured = true; EnsurePort(); }
				return true;
			}
			_root = null;
			return false;
		}
		public async Task<(Godot.Collections.Dictionary, string)> Connect()
		{
			if (!Open()) return (null, "sync folder not available (iCloud Drive off, or pick the folder again)");
			var states = new List<(string spot, Godot.Collections.Dictionary st)>();
			foreach (string spot in Spots())
			{
				byte[] body = await ReadFile(spot.PathJoin("state.json"));
				var st = body == null ? null : State(body);
				if (st != null) states.Add((spot, st));
			}
			if (states.Count == 0) return (null, "sync folder has no state.json yet (the PC has not written it)");
			_srcOfSlot.Clear();
			if (states.Count == 1)
			{
				if (states[0].st.ContainsKey("pc_saves")) foreach (var k in states[0].st["pc_saves"].AsGodotDictionary().Keys) _srcOfSlot[k.AsString()] = states[0].spot;
				return (states[0].st, null);
			}
			var merged = new Godot.Collections.Dictionary { ["version"] = 1, ["slots"] = new Godot.Collections.Dictionary(), ["known"] = new Godot.Collections.Dictionary() };
			var mslots = merged["slots"].AsGodotDictionary();
			var mknown = merged["known"].AsGodotDictionary();
			var mpcs = new Godot.Collections.Dictionary();
			foreach (var (spot, st) in states)
			{
				foreach (var k in st["slots"].AsGodotDictionary().Keys) if (!mslots.ContainsKey(k)) mslots[k] = st["slots"].AsGodotDictionary()[k];
				foreach (var k in st["known"].AsGodotDictionary().Keys) mknown[k] = st["known"].AsGodotDictionary()[k];
				if (!st.ContainsKey("pcformat") || !st.ContainsKey("pc_saves")) continue;
				merged["pcformat"] = 1;
				var pcs = st["pc_saves"].AsGodotDictionary();
				foreach (var k in pcs.Keys)
				{
					string slot = k.AsString();
					var e = pcs[k].AsGodotDictionary();
					if (mpcs.ContainsKey(k))
					{
						var o = mpcs[k].AsGodotDictionary();
						int c = string.CompareOrdinal(e["date"].AsString(), o["date"].AsString());
						if (c < 0 || (c == 0 && string.CompareOrdinal(e["sha"].AsString(), o["sha"].AsString()) <= 0)) continue;   // the newest date wins, a tie the larger SHA (as wa2sync does)
					}
					mpcs[k] = e; _srcOfSlot[slot] = spot;
				}
			}
			merged["pc_saves"] = mpcs;
			return (merged, null);
		}
		public async Task<(bool, string, byte[])> Exchange(byte[] phoneSparse)
		{
			if (!Open()) return (false, "sync folder not available", Array.Empty<byte>());
			string mine = NewLayout ? PortDir.PathJoin("progress.bin") : _root.PathJoin("progress-phone.bin");
			byte[] had = FileAccess.FileExists(mine) ? FileAccess.GetFileAsBytes(mine) : null;
			// rewrite only when it differs (every rewrite is an iCloud upload)
			if ((had == null || Sha(had) != Sha(phoneSparse)) && !WriteFile(mine, phoneSparse))
				return (false, "cannot write our progress file", Array.Empty<byte>());
			var found = new List<byte[]>();
			foreach (string spot in Spots())
			{
				byte[] b = await ReadFile(spot.PathJoin(spot == _root ? "progress-pc.bin" : "progress.bin"));
				if (b != null) found.Add(b);
			}
			if (found.Count == 0) return (true, null, new byte[4]);
			if (found.Count == 1) return (true, null, found[0]);
			var full = new byte[SysSize];
			foreach (byte[] sp in found)
			{
				int n = sp.Length >= 4 ? BitConverter.ToInt32(sp, 0) : 0, p = 4;
				for (int i = 0; i < n && p + 4 + Chunk <= sp.Length; i++, p += 4 + Chunk)
				{
					int off = BitConverter.ToInt32(sp, p);
					for (int j = 0; j < Chunk && off >= 0 && off + j < SysSize; j++) full[off + j] |= sp[p + 4 + j];
				}
			}
			return (true, null, ToSparse(full));
		}
		public async Task<(bool, string, byte[])> GetSave(string slot, string portSha)
		{
			foreach (string spot in Spots())
			{
				byte[] d = await ReadFile(spot.PathJoin("saves").PathJoin(portSha + ".sav"));
				if (d != null) return (true, null, d);
			}
			return (false, "404", Array.Empty<byte>());
		}
		public async Task<byte[]> GetPcSave(string tag)
		{
			if (!Open()) return null;
			string spot = _srcOfSlot.TryGetValue(tag == "Q" ? "98" : tag, out var s) ? s : _root;
			return await ReadFile(spot.PathJoin("from-pc").PathJoin($"save_{tag}.sav"));
		}
		public bool HasPhoneSave(string tag) => Open() && FileAccess.FileExists(OutDir.PathJoin($"save_{tag}.sav"));
		public bool PutPhoneSave(string tag, byte[] data)
		{
			if (!Open()) return false;
			DirAccess.MakeDirRecursiveAbsolute(OutDir);
			return WriteFile(OutDir.PathJoin($"save_{tag}.sav"), data);
		}
		public bool PutUnreadable(string json)
		{
			if (!Open()) return false;
			string dir = NewLayout ? PortDir : _root.PathJoin("from-phone");
			DirAccess.MakeDirRecursiveAbsolute(dir);
			return WriteFile(dir.PathJoin("unreadable.json"), json.ToUtf8Buffer());
		}
		public void End() { if (_fixed == null) Wa2FolderAccess.End(); _root = null; }

		private static bool WriteFile(string p, byte[] data)
		{
			using (var f = FileAccess.Open(p + ".part", FileAccess.ModeFlags.Write))
			{
				if (f == null) return false;
				f.StoreBuffer(data);
			}
			return DirAccess.RenameAbsolute(p + ".part", p) == Error.Ok;
		}

		private async Task<byte[]> ReadFile(string p)
		{
			string placeholder = p.GetBaseDir().PathJoin("." + p.GetFile() + ".icloud");
			bool asked = false;
			for (int i = 0; i < 40; i++)
			{
				if (FileAccess.FileExists(p))
				{
					byte[] b = FileAccess.GetFileAsBytes(p);
					if (b != null && b.Length > 0) return b;
				}
				else if (!FileAccess.FileExists(placeholder)) return null;
				if (!asked) { Wa2FolderAccess.StartDownload(p); asked = true; }
				await _s.ToSignal(_s.GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
			}
			return null;
		}
	}

	// The home address(es) first (remembered from the PC's last answer, then pcsync.cfg), 3 s each, then
	// the Tailscale name, tried three times 3 s apart (VPN On Demand or a Shortcut may only now be bringing
	// the tunnel up, tailscale.com/kb/1291). Only an answer of our own server counts (a stranger's
	// device can have the same 192.168 address on another Wi-Fi).
	private async Task<(Godot.Collections.Dictionary state, long code)> FindPc()
	{
		var tries = new List<string>();
		foreach (string u in RememberedLan()) if (!tries.Contains(u)) tries.Add(u);
		foreach (string u in _lan) if (!tries.Contains(u)) tries.Add(u);
		tries.Remove(_url);
		long code = 0;
		foreach (string u in tries)
		{
			_base = u;
			var (ok, c, body) = await Call("/v1/state", HttpClient.Method.Get, null, 3);
			var st = ok ? State(body) : null;
			if (st != null) return (st, 200);
			code = ok ? 1 : c;                       // 1: something answered, but not the sync program
		}
		_base = _url;
		for (int i = 0; i < 3; i++)
		{
			if (i > 0) await ToSignal(GetTree().CreateTimer(3), SceneTreeTimer.SignalName.Timeout);
			var (ok, c, body) = await Call("/v1/state", HttpClient.Method.Get, null, 20);
			var st = ok ? State(body) : null;
			if (st != null) return (st, 200);
			code = ok ? 1 : c;
			if (c >= 0) break;                       // the PC answered (e.g. 403): retrying will not help
		}
		return (null, code);
	}

	private static Godot.Collections.Dictionary State(byte[] body)
	{
		var v = Json.ParseString(body.GetStringFromUtf8());
		if (v.VariantType != Variant.Type.Dictionary) return null;
		var d = v.AsGodotDictionary();
		return d.ContainsKey("version") && d.ContainsKey("slots") && d.ContainsKey("known") ? d : null;
	}

	private List<string> RememberedLan()
	{
		var list = new List<string>();
		string recPath = _e.SavPath + "pcsync.json";
		if (!FileAccess.FileExists(recPath)) return list;
		var v = Json.ParseString(FileAccess.GetFileAsString(recPath));
		if (v.VariantType != Variant.Type.Dictionary || !v.AsGodotDictionary().ContainsKey("lan")) return list;
		foreach (var u in v.AsGodotDictionary()["lan"].AsGodotArray()) list.Add(u.AsString().TrimEnd('/'));
		return list;
	}

	// ---- progress ----
	private async Task SyncProgress(IPcTransport t, bool onlyIfChanged)
	{
		byte[] sparse = ToSparse(ReadSys());
		string sent = Sha(sparse);
		if (onlyIfChanged && sent == _lastSentSha) return;
		var (ok, err, body) = await t.Exchange(sparse);
		if (!ok) { Log($"progress: send failed ({err})"); return; }
		_lastSentSha = sent;
		byte[] now = ReadSys();                       // read again: the game may have set marks meanwhile
		int added = 0, n = body.Length >= 4 ? BitConverter.ToInt32(body, 0) : 0, p = 4;
		for (int i = 0; i < n && p + 4 + Chunk <= body.Length; i++, p += 4 + Chunk)
		{
			int off = BitConverter.ToInt32(body, p);
			for (int j = 0; j < Chunk && off >= 0 && off + j < SysSize; j++)
			{
				byte b = (byte)(now[off + j] | body[p + 4 + j]);
				if (b != now[off + j]) { added += System.Numerics.BitOperations.PopCount((uint)(b ^ now[off + j])); now[off + j] = b; }
			}
		}
		if (added > 0)
		{
			_e.SysSav.Seek(0);
			_e.SysSav.StoreBuffer(now);
			_e.SysSav.Flush();
			Log($"progress: {added} flags from the PC");
		}
		else GD.Print("pcsync: progress: 0 flags from the PC");
	}

	private byte[] ReadSys()
	{
		_e.SysSav.Seek(0);
		byte[] b = _e.SysSav.GetBuffer(SysSize);
		return b.Length == SysSize ? b : new byte[SysSize];
	}

	// sparse: u32 count, then per non-zero chunk: u32 offset, 256 bytes
	private static byte[] ToSparse(byte[] b)
	{
		var outp = new List<byte>(65536);
		int n = 0;
		outp.AddRange(BitConverter.GetBytes(0));
		for (int off = 0; off < b.Length; off += Chunk)
		{
			int len = Math.Min(Chunk, b.Length - off);
			if (Array.FindIndex(b, off, len, x => x != 0) < 0) continue;
			outp.AddRange(BitConverter.GetBytes(off));
			var c = new byte[Chunk];
			Array.Copy(b, off, c, 0, len);
			outp.AddRange(c);
			n++;
		}
		var arr = outp.ToArray();
		BitConverter.GetBytes(n).CopyTo(arr, 0);
		return arr;
	}

	// ---- saves ----
	private async Task SyncSaves(IPcTransport t, Godot.Collections.Dictionary state)
	{
		var slots = state["slots"].AsGodotDictionary();
		var known = state["known"].AsGodotDictionary();       // port_sha -> pc_sha: saves made from PC saves
		string recPath = _e.SavPath + "pcsync.json";
		Godot.Collections.Dictionary rec = null;
		if (FileAccess.FileExists(recPath))
		{
			var rv = Json.ParseString(FileAccess.GetFileAsString(recPath));
			if (rv.VariantType == Variant.Type.Dictionary) rec = rv.AsGodotDictionary();
		}
		rec ??= new Godot.Collections.Dictionary();
		foreach (string k in new[] { "slots", "skipped", "hashes" })
			if (!rec.ContainsKey(k)) rec[k] = new Godot.Collections.Dictionary();
		if (state.ContainsKey("lan")) rec["lan"] = state["lan"];      // the PC's home address now
		var mine = rec["slots"].AsGodotDictionary();
		var skippedRec = rec["skipped"].AsGodotDictionary();
		var hashes = rec["hashes"].AsGodotDictionary();       // slot -> "mtime size sha": hash a file only when it changed
		var got = new List<string>();
		var kept = new List<string>();
		var keys = new List<string>();
		await SyncTwoWay(t, state, rec, hashes, got, kept);
		foreach (var key in slots.Keys) keys.Add(key.AsString());
		keys.Sort();
		foreach (string slot in keys)
		{
			var s = slots[slot].AsGodotDictionary();
			if (s["status"].AsString() != "ready" || slot.Length != 2 || slot == "99") continue;
			string want = s["port_sha"].AsString(), path = _e.SavPath + $"sav{slot}.sav";
			string have = FileSha(path, slot, hashes);
			if (have == want) { mine[slot] = want; continue; }
			// Same PC save, only made earlier (the October import, before saves got the PC's date): keep.
			if (have != null && known.ContainsKey(have) && known[have].AsString() == s["pc_sha"].AsString()) { mine[slot] = have; continue; }
			bool pcCopy = have == null || (mine.ContainsKey(slot) && mine[slot].AsString() == have) || known.ContainsKey(have);
			if (!pcCopy)
			{
				if (slot != "98" && (!skippedRec.ContainsKey(slot) || skippedRec[slot].AsString() != want)) kept.Add(slot);
				skippedRec[slot] = want;
				continue;
			}
			var (ok, code, data) = await t.GetSave(slot, want);
			if (!ok || Sha(data) != want) { Log($"slot {slot}: download failed ({code})"); continue; }
			// The player may have saved into this slot while the download ran: look again, keep theirs.
			if (FileSha(path, slot, hashes) != have) { Log($"slot {slot}: saved on the phone meanwhile, kept"); if (slot != "98") kept.Add(slot); skippedRec[slot] = want; continue; }
			if (have != null) Backup(path, slot);
			using (var f = FileAccess.Open(path + ".part", FileAccess.ModeFlags.Write)) f.StoreBuffer(data);
			DirAccess.RenameAbsolute(path + ".part", path);
			mine[slot] = want;
			FileSha(path, slot, hashes);
			got.Add(slot);
			Log($"slot {slot}: from the PC ({s["scene"]} line {s["line"].AsInt32()})");
		}
		using (var f = FileAccess.Open(recPath + ".part", FileAccess.ModeFlags.Write)) f.StoreString(Json.Stringify(rec, "\t"));
		DirAccess.RenameAbsolute(recPath + ".part", recPath);
		if (got.Count > 0 || kept.Count > 0)
		{
			string note = got.Count == 1 ? "1 save from the PC" : got.Count > 1 ? $"{got.Count} saves from the PC" : "";
			if (kept.Count > 0) note += (note == "" ? "" : "\n") + KeptText(kept);
			_pendingNote = note;
			if (_e.UiMgr?.LoadSaveMenu?.Visible == true) _e.UiMgr.LoadSaveMenu.Refresh();
		}
	}

	// ---- two-way PC-format saves (state.json "pcformat": 1, folder mode only) ----
	// from-pc/save_NN.sav (+ save_Q = slot 98) are the PC's own saves; we read them natively
	// (Wa2PcSaveFormat.PcToPort) and write ours as from-phone/save_NN.sav (PortToPc). Per slot pcsync.json
	// "two" remembers: port = our file's SHA when last in step, remote = the PC copy's SHA when last in step,
	// exp / expPort = the PC-format export we last offered and the local SHA it came from. Rules per slot:
	//   only the PC copy changed       -> import it (backup of our file first, SHA check, .part + rename)
	//   only our file changed          -> export it (the PC writes it into its save folder when WA2.exe is closed)
	//   both changed (a conflict)      -> our file is kept and exported; the PC keeps the newer of the two and puts
	//                                     the other in a free slot. We take the PC's copy of this slot only after our
	//                                     export shows up under another slot (moved), or is the PC's copy (it won).
	//   a PC save we cannot read (a sub-scene save) -> named in from-phone/unreadable.json; the PC converts it by
	//                                     replay and the older state.json "slots" path below brings it in.
	// A phone-made save is never replaced without the PC copy having changed AND ours being unchanged.
	private static byte[] ScriptBytes(string n) => Wa2Resource.LoadFileBuffer(n + ".bnr");
	private static bool HasResource(string f) => Wa2Resource.FileDic.ContainsKey(f.ToLowerInvariant());
	private bool _again;

	private async Task SyncTwoWay(IPcTransport t, Godot.Collections.Dictionary state, Godot.Collections.Dictionary rec,
		Godot.Collections.Dictionary hashes, List<string> got, List<string> kept)
	{
		if (!state.ContainsKey("pcformat") || !state.ContainsKey("pc_saves")) return;
		var pcs = state["pc_saves"].AsGodotDictionary();                       // slot -> {sha, date}
		foreach (string k in new[] { "two", "unreadable", "exportfail" })
			if (!rec.ContainsKey(k)) rec[k] = new Godot.Collections.Dictionary();
		var two = rec["two"].AsGodotDictionary();
		var unreadRec = rec["unreadable"].AsGodotDictionary();                 // slot -> PC sha we could not read
		var legacy = rec["slots"].AsGodotDictionary();
		var skippedRec = rec["skipped"].AsGodotDictionary();
		var unreadNow = new Godot.Collections.Dictionary();
		var slots = new SortedSet<string>(StringComparer.Ordinal);
		foreach (var k in pcs.Keys) slots.Add(k.AsString());
		for (int i = 0; i <= 98; i++) if (FileAccess.FileExists(_e.SavPath + $"sav{i:D2}.sav")) slots.Add(i.ToString("D2"));
		string templatePath = _e.SavPath + "pcsync-template.sav";
		foreach (string slot in slots)
		{
			if (slot == "99" || slot.Length != 2) continue;
			string tag = slot == "98" ? "Q" : slot, path = _e.SavPath + $"sav{slot}.sav";
			string remote = pcs.ContainsKey(slot) ? pcs[slot].AsGodotDictionary()["sha"].AsString() : null;
			if (remote != null && unreadRec.ContainsKey(slot) && unreadRec[slot].AsString() == remote) { unreadNow[slot] = remote; continue; }
			string local = FileSha(path, slot, hashes);
			var S = two.ContainsKey(slot) ? two[slot].AsGodotDictionary() : new Godot.Collections.Dictionary();
			string G(string k) => S.ContainsKey(k) && S[k].VariantType == Variant.Type.String ? S[k].AsString() : null;
			string lPort = G("port"), lRemote = G("remote"), lExp = G("exp"), lExpPort = G("expPort");
			// first sight of a slot: our copy still equal to the replay-converted PC save counts as unchanged
			if (S.Count == 0 && local != null && remote != null && legacy.ContainsKey(slot) && legacy[slot].AsString() == local) lPort = local;
			bool remoteChanged = remote != null && remote != lRemote, localChanged = local != null && local != lPort;
			if (remote != null && remote == lExp)                               // our own export, back from the PC
			{
				remoteChanged = false; lRemote = remote;
				if (local == lExpPort) { lPort = local; localChanged = false; }
			}
			bool import = false, export = false;
			if (remoteChanged && !localChanged) import = true;
			else if (!remoteChanged && localChanged) export = true;
			else if (remoteChanged && localChanged)
			{
				export = true;
				if (lExp != null)
					foreach (var k in pcs.Keys)
						if (k.AsString() != slot && pcs[k].AsGodotDictionary()["sha"].AsString() == lExp) { import = true; export = false; break; }
				if (export && (!skippedRec.ContainsKey(slot) || skippedRec[slot].AsString() != remote)) { if (slot != "98") kept.Add(slot); skippedRec[slot] = remote; }
			}
			if (import)
			{
				byte[] pc = await t.GetPcSave(tag);
				if (pc == null || Sha(pc) != remote) { Log($"slot {slot}: PC save not downloaded yet"); goto store; }
				byte[] port;
				try { port = Wa2PcSaveFormat.PcToPort(pc, ScriptBytes, HasResource); }
				catch (Exception ex)
				{
					Log($"slot {slot}: PC save not read natively ({ex.Message}); the PC converts it instead");
					unreadNow[slot] = remote; goto store;
				}
				if (FileSha(path, slot, hashes) != local) { Log($"slot {slot}: saved on the phone meanwhile, kept"); if (slot != "98") kept.Add(slot); goto store; }
				if (local != null) Backup(path, slot);
				using (var f = FileAccess.Open(path + ".part", FileAccess.ModeFlags.Write)) f.StoreBuffer(port);
				DirAccess.RenameAbsolute(path + ".part", path);
				using (var f = FileAccess.Open(templatePath, FileAccess.ModeFlags.Write)) f.StoreBuffer(pc);
				string now = FileSha(path, slot, hashes);
				S["port"] = now; S["remote"] = remote; S.Remove("exp"); S.Remove("expPort"); legacy[slot] = now;
				got.Add(slot);
				Log($"slot {slot}: from the PC, native");
				goto done;
			}
			if (export)
			{
				var fails = rec["exportfail"].AsGodotDictionary();
				if (fails.ContainsKey(slot) && fails[slot].AsString() == local) goto store;
				byte[] tpl = FileAccess.FileExists(templatePath) ? FileAccess.GetFileAsBytes(templatePath) : await t.GetPcSave(tag);
				byte[] pcb;
				try { pcb = Wa2PcSaveFormat.PortToPc(FileAccess.GetFileAsBytes(path), tpl, ScriptBytes); }
				catch (Exception ex)
				{
					Log($"slot {slot}: not offered to the PC ({ex.Message})");
					fails[slot] = local; goto store;
				}
				string exp = Sha(pcb);
				if (remote == exp) { lPort = local; lRemote = remote; S.Remove("exp"); S.Remove("expPort"); goto store; }   // the PC already has this very save
				if (exp != lExp || !t.HasPhoneSave(tag))
				{
					if (!t.PutPhoneSave(tag, pcb)) { Log($"slot {slot}: cannot write from-phone/save_{tag}.sav"); goto store; }
					Log($"slot {slot}: offered to the PC");
				}
				lExp = exp; lExpPort = local;
			}
			store:
			if (lPort != null) S["port"] = lPort;
			if (lRemote != null) S["remote"] = lRemote;
			if (lExp != null) { S["exp"] = lExp; S["expPort"] = lExpPort ?? ""; }
			done:
			if (S.Count > 0) two[slot] = S;
		}
		rec["unreadable"] = unreadNow;
		string json = Json.Stringify(unreadNow);
		if (!rec.ContainsKey("unreadableSent") ? unreadNow.Count > 0 : rec["unreadableSent"].AsString() != json)
			if (t.PutUnreadable(json)) rec["unreadableSent"] = json;
	}
	// SHA-256 of a save, remembered with its modification time and size (hashing ~80 saves on every
	// return to the app would stall a frame).
	private static string FileSha(string path, string slot, Godot.Collections.Dictionary hashes)
	{
		if (!FileAccess.FileExists(path)) { hashes.Remove(slot); return null; }
		string stamp = $"{FileAccess.GetModifiedTime(path)} {FileAccess.GetSize(path)}";
		if (hashes.ContainsKey(slot))
		{
			string[] h = hashes[slot].AsString().Split(' ');
			if (h.Length == 3 && $"{h[0]} {h[1]}" == stamp) return h[2];
		}
		string sha = Sha(FileAccess.GetFileAsBytes(path));
		hashes[slot] = stamp + " " + sha;
		return sha;
	}

	// One line of at most 40 letters (the notice box): slot numbers as the Load screen shows them.
	private static string KeptText(List<string> kept)
	{
		var names = kept.ConvertAll(k => "slot " + (int.Parse(k) + 1).ToString("00"));
		string t = "Kept phone save: " + string.Join(", ", names);
		return t.Length <= 40 ? t : $"Kept {kept.Count} phone saves (not replaced)";
	}

	// Copy of a save about to be replaced; the newest 200 are kept (a first native import replaces up to 80 slots at once).
	private void Backup(string path, string slot)
	{
		string dir = _e.SavPath + "pcsync-backup";
		DirAccess.MakeDirRecursiveAbsolute(dir);
		DirAccess.CopyAbsolute(path, $"{dir}/sav{slot}-{Time.GetDatetimeStringFromSystem().Replace(":", "").Replace("-", "")}.sav");
		var files = new List<(ulong t, string f)>();
		foreach (string f in DirAccess.GetFilesAt(dir)) files.Add((FileAccess.GetModifiedTime($"{dir}/{f}"), f));
		files.Sort();
		for (int i = 0; i < files.Count - 200; i++) DirAccess.RemoveAbsolute($"{dir}/{files[i].f}");
	}

	// The note waits for the title or the Load screen, so it never covers the story. It closes itself
	// after 3 s (as "File Saved" does after 1 s), but only if it is still the notice on top.
	private void ShowNoteIfIdle()
	{
		if (_pendingNote == "" || _e.UiMgr == null) return;
		var top = _e.UiMgr.UiQueue.Count > 0 ? _e.UiMgr.UiQueue.Peek() : null;
		bool idle = top == _e.UiMgr.LoadSaveMenu || (top == null && _e.State == Wa2EngineMain.GameState.TITLE);
		if (!idle) return;
		string note = _pendingNote; _pendingNote = "";
		Log("note: " + note.Replace("\n", " / "));
		var c = _e.UiMgr.UIConfirm;
		_e.UiMgr.OpenConfirm("", note, false, () => { });
		GetTree().CreateTimer(3).Timeout += () =>
		{
			if (_e.UiMgr.UiQueue.Count > 0 && _e.UiMgr.UiQueue.Peek() == c && c.TipLabel.Text == note && !c.ConfirmMessage.Visible)
				c.Close();
		};
	}

	public static void LoadScreenOpened()
	{
		if (_sync == null && _eng != null && AutoFolder) Attach(_eng);
		if (_sync == null) return;
		// Open() runs before the Load screen is pushed: show a waiting note on the next frame.
		Callable.From(() => _sync.ShowNoteIfIdle()).CallDeferred();
		Request("load");
	}

	// ---- HTTP ----
	private async Task<(bool ok, long code, byte[] body)> Get(string p) => await Call(p, HttpClient.Method.Get, null, 20);
	private async Task<(bool ok, long code, byte[] body)> Send(string p, byte[] data) => await Call(p, HttpClient.Method.Post, data, 20);

	// Signed request to the address found by FindPc: X-WA2-Auth = "<unix s>.<hex HMAC-SHA256(key,
	// "<s>\n<METHOD>\n<path>\n<hex SHA-256 of body>")>" (wa2sync.py checks it within 5 minutes).
	private async Task<(bool ok, long code, byte[] body)> Call(string p, HttpClient.Method m, byte[] data, double timeout)
	{
		string ts = ((long)Time.GetUnixTimeFromSystem()).ToString();
		string msg = $"{ts}\n{(m == HttpClient.Method.Post ? "POST" : "GET")}\n{p}\n{Sha(data ?? Array.Empty<byte>())}";
		string sig = new Crypto().HmacDigest(HashingContext.HashType.Sha256, _key.ToUtf8Buffer(), msg.ToUtf8Buffer()).HexEncode();
		string[] headers = { $"X-WA2-Auth: {ts}.{sig}", "X-WA2-Sparse: 1", "Content-Type: application/octet-stream" };
		_http.Timeout = timeout;
		string url = (_base ?? _url) + p;
		Error err = data == null ? _http.Request(url, headers, m) : _http.RequestRaw(url, headers, m, data);
		if (err != Error.Ok) return (false, (long)err, Array.Empty<byte>());
		var r = await ToSignal(_http, HttpRequest.SignalName.RequestCompleted);
		long result = r[0].AsInt64(), code = r[1].AsInt64();
		byte[] body = r[3].AsByteArray();
		bool ok = result == (long)HttpRequest.Result.Success && code == 200;
		return (ok, ok ? code : (result != (long)HttpRequest.Result.Success ? -result : code), body);
	}

	private static string Sha(byte[] b)
	{
		var h = new HashingContext();
		h.Start(HashingContext.HashType.Sha256);
		h.Update(b);
		return h.Finish().HexEncode();
	}

	// Console always; boot.log (rewritten whole on every line) only when the message changes, so an
	// offline PC does not grow it every 5 minutes.
	private void Log(string s)
	{
		GD.Print("pcsync: " + s);
		if (s == _lastLogged) return;
		_lastLogged = s;
		_e.BootLog("PcSync: " + s);
	}
}
