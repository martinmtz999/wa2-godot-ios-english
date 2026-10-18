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
// When the game starts, returns to the front, or opens the Load screen (and every 5 min, progress only):
//  - progress (sys.sav read marks, CG unlocks, system flags) is merged both ways with a bitwise OR,
//    so neither side loses a flag; only non-zero 256-byte chunks travel ("sparse");
//  - each converted PC save goes to the same slot, unless the slot holds a save made on this phone:
//    that one is kept and the PC one skipped (named once in the note; the quick save silently). A
//    replaced PC copy is backed up to sav/pcsync-backup/ (newest 30); downloads are checked against
//    their SHA-256, written to .part and renamed; the slot is checked again right before writing.
//  - the note waits for the title or the Load screen and closes itself after 3 s.
// Godot APIs only (HttpRequest, HashingContext, Json): no native .NET crypto/zlib on iOS.
public partial class Wa2PcSync : Node
{
	private const int SysSize = 0x269480, Chunk = 256;
	private static Wa2PcSync _sync;
	private Wa2EngineMain _e;
	private HttpRequest _http;
	private string _url, _key, _base;
	private readonly List<string> _lan = new();
	private bool _busy, _ranOnce;
	private ulong _lastRunMs;
	private string _pendingNote = "", _lastLogged = "", _lastSentSha = "";
	private double _timer;

	public static void Attach(Wa2EngineMain e)
	{
		if (_sync != null) return;
		try
		{
			string cfgPath = OS.GetUserDataDir().PathJoin("pcsync.cfg");
			if (!FileAccess.FileExists(cfgPath)) { e.BootLog("PcSync: off (no pcsync.cfg)"); return; }
			var v = Json.ParseString(FileAccess.GetFileAsString(cfgPath));
			var cfg = v.VariantType == Variant.Type.Dictionary ? v.AsGodotDictionary() : null;
			if (cfg == null || !cfg.ContainsKey("url") || !cfg.ContainsKey("key")) { e.BootLog("PcSync: off (pcsync.cfg unreadable)"); return; }
			var s = new Wa2PcSync { _e = e, _url = cfg["url"].AsString().TrimEnd('/'), _key = cfg["key"].AsString(), Name = "Wa2PcSync" };
			if (cfg.ContainsKey("lan")) foreach (var u in cfg["lan"].AsGodotArray()) s._lan.Add(u.AsString().TrimEnd('/'));
			s._http = new HttpRequest { Timeout = 20, UseThreads = true };
			s.AddChild(s._http);
			e.AddChild(s);
			_sync = s;
			e.BootLog("PcSync: on, " + s._url);
		}
		catch (Exception ex) { e.BootLog("PcSync: off (" + ex.Message + ")"); }
	}

	// why: "start", "resume", "load", "timer". At most every 15 s, except the first run and the Load screen.
	public static void Request(string why) => _ = _sync?.Run(why);

	public override void _Process(double delta)
	{
		_timer += delta;
		if (_timer > 300) { _timer = 0; Request("timer"); }   // progress to the PC every 5 min while playing
	}

	private async Task Run(string why)
	{
		if (_busy || _e.SysSav == null) return;
		if (_ranOnce && why != "load" && Time.GetTicksMsec() - _lastRunMs < 15000) return;
		_busy = true; _ranOnce = true; _lastRunMs = Time.GetTicksMsec();
		try
		{
			// every 5 min: progress only, only when it changed, to the address that worked last time
			if (why == "timer") { if (_base != null) await SyncProgress(true); return; }
			var (state, code) = await FindPc();
			if (state == null) { _base = null; Log(code == 1 ? "PC not found (an address answered, not the sync program)" : $"PC not reachable ({code})"); return; }
			await SyncProgress(false);
			await SyncSaves(state);
		}
		catch (Exception ex) { Log($"{why}: error {ex.Message}"); }
		finally { _busy = false; ShowNoteIfIdle(); }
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
	private async Task SyncProgress(bool onlyIfChanged)
	{
		byte[] sparse = ToSparse(ReadSys());
		string sent = Sha(sparse);
		if (onlyIfChanged && sent == _lastSentSha) return;
		var (ok, code, body) = await Send("/v1/sys", sparse);
		if (!ok) { Log($"progress: send failed ({code})"); return; }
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
	private async Task SyncSaves(Godot.Collections.Dictionary state)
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
			var (ok, code, data) = await Get($"/v1/slot/{slot}");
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

	// Copy of a save about to be replaced; the newest 30 are kept.
	private void Backup(string path, string slot)
	{
		string dir = _e.SavPath + "pcsync-backup";
		DirAccess.MakeDirRecursiveAbsolute(dir);
		DirAccess.CopyAbsolute(path, $"{dir}/sav{slot}-{Time.GetDatetimeStringFromSystem().Replace(":", "").Replace("-", "")}.sav");
		var files = new List<(ulong t, string f)>();
		foreach (string f in DirAccess.GetFilesAt(dir)) files.Add((FileAccess.GetModifiedTime($"{dir}/{f}"), f));
		files.Sort();
		for (int i = 0; i < files.Count - 30; i++) DirAccess.RemoveAbsolute($"{dir}/{files[i].f}");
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
