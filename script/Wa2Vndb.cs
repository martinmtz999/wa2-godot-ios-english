using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

// Optional VNDB link (API v2 "Kana", https://api.vndb.org/kana). Off until the player pastes a VNDB
// token (vndb.org -> My Account -> Applications -> new token with "Read and write list" permission)
// in Options -> OPTION 4 -> Stats / VNDB. With no token nothing is sent and nothing is queued.
//
// What it does for the one VNDB entry (VnId):
//   first chapter started  -> label Playing + started date (the date is kept if VNDB already has one;
//                             nothing is changed when the entry is already Finished)
//   Closing Chapter / Coda ends -> label Finished (Playing removed) + finished date,
//                             then one "Rate it?" prompt; the answer n (1-10) is sent as vote n*10
// Reading time cannot be sent (length votes are website-only); it stays in the local stats.
//
// The token lives in user://vndb.cfg and updates wait in user://vndb-queue.json: both in the app's own
// folder, never in saves or the sync folder, never logged. Updates are queued first and sent in the
// background in order; offline they wait for the next start, return to the title or return to the app.
// The game never waits for the network. Godot APIs only (HttpRequest, Json), like Wa2PcSync.
public partial class Wa2Vndb : Node
{
	// WHITE ALBUM2 on VNDB: https://vndb.org/v7771. VNDB lists the Introductory Chapter, Closing Chapter
	// and Coda as releases of this one entry (looked up with POST /vn on 2026-12-06; there is no
	// separate entry per chapter).
	public const string VnId = "v7771";
	public const string VnTitle = "WHITE ALBUM2";
	private const string DefaultApi = "https://api.vndb.org/kana";
	private const int LabelPlaying = 1, LabelFinished = 2, LabelStalled = 3, LabelDropped = 4;

	private static Wa2Vndb _n;
	private static string _api = DefaultApi, _token = "", _uid = "", _name = "", _note = "";
	private static List<Godot.Collections.Dictionary> _queue = new();
	private static Task _chain = Task.CompletedTask;
	private HttpRequest _http;

	private static string CfgPath => OS.GetUserDataDir().PathJoin("vndb.cfg");
	private static string QueuePath => OS.GetUserDataDir().PathJoin("vndb-queue.json");

	public static bool Linked => _token != "";
	public static string UserName => _name;
	// A short line for the Stats panel: why the last send did not happen. Empty when all is well.
	public static string Note => _note;
	public static int QueueLength => _queue.Count;

	public static void Init(Wa2EngineMain e)
	{
		if (_n != null) return;
		foreach (string a in OS.GetCmdlineUserArgs())
			if (a.StartsWith("--vndb-api=")) _api = a["--vndb-api=".Length..].TrimEnd('/');   // tests only: the phone has no arguments
		try
		{
			var c = new ConfigFile();
			if (c.Load(CfgPath) == Error.Ok)
			{
				_token = c.GetValue("vndb", "token", "").AsString();
				_uid = c.GetValue("vndb", "user", "").AsString();
				_name = c.GetValue("vndb", "name", "").AsString();
			}
			LoadQueue();
		}
		catch (Exception ex) { GD.Print("vndb: could not read settings: " + ex.Message); }
		_n = new Wa2Vndb { Name = "Wa2Vndb" };
		_n._http = new HttpRequest { Timeout = 10, UseThreads = true };
		_n.AddChild(_n._http);
		e.AddChild(_n);
		GD.Print("vndb: " + (Linked ? $"linked, {_queue.Count} update(s) waiting" : "off (no token)"));
		if (Linked && _queue.Count > 0 && !Wa2StatsTest.Enabled) _ = Flush();
	}

	// ---- link / unlink ----
	// Checks the token with GET /authinfo. Returns the line to show.
	public static async Task<string> Link(string token)
	{
		token = (token ?? "").Trim();
		if (token == "") return "VNDB: paste a token first";
		if (_n == null) return "VNDB: not ready";
		string result = "";
		await Serialize(async () => result = await _n.LinkInner(token));
		return result;
	}

	private async Task<string> LinkInner(string token)
	{
		var (res, code, body) = await Call(HttpClient.Method.Get, "/authinfo", null, token);
		if (res != 0) return "VNDB: could not reach VNDB, try again";
		if (code == 401 || code == 403) return "VNDB: token not accepted";
		if (code != 200) return $"VNDB: error {code}, try again later";
		var v = Json.ParseString(body);
		if (v.VariantType != Variant.Type.Dictionary) return "VNDB: unexpected answer, try again later";
		var d = v.AsGodotDictionary();
		bool canWrite = d.ContainsKey("permissions") && d["permissions"].AsGodotArray().Any(p => p.AsString() == "listwrite");
		if (!canWrite) return "VNDB: token needs list write permission";
		_token = token;
		_uid = d.ContainsKey("id") ? d["id"].AsString() : "";
		_name = d.ContainsKey("username") ? d["username"].AsString() : "";
		_note = "";
		var c = new ConfigFile();
		c.SetValue("vndb", "token", _token);
		c.SetValue("vndb", "user", _uid);
		c.SetValue("vndb", "name", _name);
		c.Save(CfgPath);
		GD.Print("vndb: linked as " + _name);
		return "VNDB: linked as " + _name;
	}

	// Deletes the token file and anything still waiting to be sent.
	public static void Unlink()
	{
		_token = ""; _uid = ""; _name = ""; _note = "";
		_queue.Clear();
		if (FileAccess.FileExists(CfgPath)) DirAccess.RemoveAbsolute(CfgPath);
		if (FileAccess.FileExists(QueuePath)) DirAccess.RemoveAbsolute(QueuePath);
		Wa2Stats.ResetVndb();
		GD.Print("vndb: unlinked");
	}

	// ---- what the game reports ----
	public static void OnChapterStart() => Enqueue("start");
	public static void OnChapterFinished() => Enqueue("finish");

	// The prompt's answer, 1-10 (VNDB votes go 10-100).
	public static void Rate(int n)
	{
		if (!Linked || n < 1 || n > 10) return;
		Wa2Stats.SetRateState("voted");
		Enqueue("vote", n * 10);
	}
	public static void SkipRating() => Wa2Stats.SetRateState("skipped");

	// Title menu shown / back in the app: send what is waiting; ask for the rating once after the story's end.
	public static void OnTitle()
	{
		if (!Linked || Wa2StatsTest.Enabled) return;
		if (_queue.Count > 0) _ = Flush();
		if (Wa2Stats.RateState == "pending") Callable.From(Wa2StatsPanel.OpenRating).CallDeferred();
	}
	public static void OnResume()
	{
		if (Linked && _queue.Count > 0 && !Wa2StatsTest.Enabled) _ = Flush();
	}

	private static void Enqueue(string op, int vote = 0)
	{
		if (!Linked) return;                    // no token: nothing queued, nothing sent
		var d = new Godot.Collections.Dictionary { { "op", op }, { "date", Time.GetDateStringFromSystem() } };
		if (op == "vote") d["vote"] = vote;
		_queue.Add(d);
		SaveQueue();
		_ = Flush();
	}

	// ---- queue file ----
	private static void LoadQueue()
	{
		_queue = new();
		if (!FileAccess.FileExists(QueuePath)) return;
		var v = Json.ParseString(FileAccess.GetFileAsString(QueuePath));
		if (v.VariantType != Variant.Type.Array) return;
		foreach (var x in v.AsGodotArray())
			if (x.VariantType == Variant.Type.Dictionary) _queue.Add(x.AsGodotDictionary());
	}
	private static void SaveQueue()
	{
		if (_queue.Count == 0) { if (FileAccess.FileExists(QueuePath)) DirAccess.RemoveAbsolute(QueuePath); return; }
		var a = new Godot.Collections.Array();
		foreach (var d in _queue) a.Add(d);
		using var f = FileAccess.Open(QueuePath, FileAccess.ModeFlags.Write);
		f?.StoreString(Json.Stringify(a, "\t"));
	}

	// ---- sending ----
	// One request at a time (one HttpRequest node), in the order asked.
	private static Task Serialize(Func<Task> work)
	{
		var prev = _chain;
		async Task Run()
		{
			try { await prev; } catch (Exception) { }
			try { await work(); } catch (Exception ex) { GD.Print("vndb: " + ex.Message); }
		}
		_chain = Run();
		return _chain;
	}

	public static Task Flush() => _n == null ? Task.CompletedTask : Serialize(_n.FlushInner);

	private enum Outcome { Done, Retry, Drop, Revoked }

	private async Task FlushInner()
	{
		while (Linked && _queue.Count > 0)
		{
			var op = _queue[0];
			Outcome o;
			try { o = await Send(op); }
			catch (Exception ex) { GD.Print("vndb: " + ex.Message); o = Outcome.Retry; }
			if (o == Outcome.Retry) { _note = "VNDB: offline, will retry"; return; }
			if (o == Outcome.Revoked)
			{
				Unlink();
				_note = "VNDB: token rejected, link it again";
				return;
			}
			_note = "";
			_queue.RemoveAt(0);
			SaveQueue();
		}
	}

	private async Task<Outcome> Send(Godot.Collections.Dictionary op)
	{
		string kind = op["op"].AsString(), date = op.ContainsKey("date") ? op["date"].AsString() : Time.GetDateStringFromSystem();
		var patch = new Godot.Collections.Dictionary();
		if (kind == "start")
		{
			// Look at the entry first: keep a start date VNDB already has, leave a Finished entry alone.
			var q = new Godot.Collections.Dictionary
			{
				{ "user", _uid }, { "fields", "id, started, labels{id}" },
				{ "filters", new Godot.Collections.Array { "id", "=", VnId } }, { "results", 1 },
			};
			var (res, code, body) = await Call(HttpClient.Method.Post, "/ulist", q, _token);
			var bad = Classify(res, code);
			if (bad != null) return bad.Value;
			bool hasStarted = false;
			var v = Json.ParseString(body);
			if (v.VariantType == Variant.Type.Dictionary && v.AsGodotDictionary().ContainsKey("results"))
			{
				var results = v.AsGodotDictionary()["results"].AsGodotArray();
				if (results.Count > 0)
				{
					var entry = results[0].AsGodotDictionary();
					if (entry.ContainsKey("labels") && entry["labels"].AsGodotArray().Any(l => l.AsGodotDictionary().ContainsKey("id") && l.AsGodotDictionary()["id"].AsInt32() == LabelFinished))
						return Outcome.Drop;
					hasStarted = entry.ContainsKey("started") && entry["started"].VariantType == Variant.Type.String;
				}
			}
			patch["labels_set"] = new Godot.Collections.Array { LabelPlaying };
			patch["labels_unset"] = new Godot.Collections.Array { LabelStalled, LabelDropped };   // the API does not unset the others by itself
			if (!hasStarted) patch["started"] = date;
		}
		else if (kind == "finish")
		{
			patch["labels_set"] = new Godot.Collections.Array { LabelFinished };
			patch["labels_unset"] = new Godot.Collections.Array { LabelPlaying };
			patch["finished"] = date;
		}
		else if (kind == "vote") patch["vote"] = op["vote"].AsInt32();
		else return Outcome.Drop;
		var (r2, c2, _) = await Call(HttpClient.Method.Patch, "/ulist/" + VnId, patch, _token);
		return Classify(r2, c2) ?? Outcome.Done;
	}

	// null = the call worked (200 / 204).
	private static Outcome? Classify(long res, long code)
	{
		if (res != 0) return Outcome.Retry;                   // no connection, timeout
		if (code == 200 || code == 204) return null;
		if (code == 401 || code == 403) return Outcome.Revoked;
		if (code == 429 || code >= 500) return Outcome.Retry;
		GD.Print($"vndb: update refused ({code}), dropped");
		return Outcome.Drop;
	}

	// (HttpRequest result: 0 = got an answer, HTTP status, body)
	private async Task<(long res, long code, string body)> Call(HttpClient.Method m, string path, Godot.Collections.Dictionary json, string token)
	{
		string[] headers = { "Authorization: token " + token, "Content-Type: application/json", "Accept: application/json" };
		Error err = _http.Request(_api + path, headers, m, json == null ? "" : Json.Stringify(json));
		if (err != Error.Ok) return (1, 0, "");
		var r = await ToSignal(_http, HttpRequest.SignalName.RequestCompleted);
		return (r[0].AsInt64(), r[1].AsInt64(), r[3].AsByteArray().GetStringFromUtf8());
	}
}
