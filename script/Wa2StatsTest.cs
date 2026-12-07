using Godot;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

// Headless VNDB check (tools/stats/test_stats_vndb.py starts it against a local fake VNDB server).
//   godot --headless --audio-driver Dummy --path . -- --vndb-test=<scenario> --vndb-api=http://127.0.0.1:PORT/kana
// It calls what the engine hooks call (Wa2Stats.OnScene / OnScriptEnd, Wa2Vndb.Rate) and prints
// "vndb-test: key=value" lines; the Python side checks those and what the fake server received.
// Use a scratch XDG_DATA_HOME: the scenarios write vndb.cfg, vndb-queue.json and stats.json.
public partial class Wa2StatsTest : Node
{
	private static readonly string[] Args = OS.GetCmdlineUserArgs();
	public static readonly string Scenario = Args.FirstOrDefault(a => a.StartsWith("--vndb-test="))?["--vndb-test=".Length..];
	public static bool Enabled => Scenario != null;
	public const string GoodToken = "fake-token-0123456789";
	private Wa2EngineMain E => Wa2EngineMain.Engine;

	public static void Attach(Wa2EngineMain e)
	{
		if (!Enabled) return;
		e.GetTree().Root.CallDeferred(Node.MethodName.AddChild, new Wa2StatsTest { Name = "Wa2StatsTest" });
	}

	public override void _Ready() => _ = Run();

	private static void Say(string k, object v) => GD.Print($"vndb-test: {k}={v}");
	private async Task Sleep(double s) => await ToSignal(GetTree().CreateTimer(s), SceneTreeTimer.SignalName.Timeout);

	// What the game does on a script change / at a script's GoTitle, timed: neither may wait for the network.
	private static long Event(Action a)
	{
		var sw = Stopwatch.StartNew();
		a();
		sw.Stop();
		return sw.ElapsedMilliseconds;
	}

	private async Task Run()
	{
		try
		{
			for (int i = 0; i < 2400 && (E == null || E.State == Wa2EngineMain.GameState.NONE); i++) await Sleep(0.05);
			Say("booted", E != null);
			await Body();
		}
		catch (Exception ex) { Say("exception", ex.ToString().Replace("\n", " | ")); }
		Say("done", 1);
		GetTree().Quit(0);
	}

	private async Task Body()
	{
		switch (Scenario)
		{
			case "format":
				Say("t45", Wa2Stats.FormatTime(45));
				Say("t300", Wa2Stats.FormatTime(300));
				Say("t45600", Wa2Stats.FormatTime(12 * 3600 + 40 * 60));
				Say("chap1", Wa2Stats.ChapterOf("1008_020"));
				Say("chap2", Wa2Stats.ChapterOf("2301"));
				Say("chap3", Wa2Stats.ChapterOf("3014_2"));
				Say("chapx", Wa2Stats.ChapterOf("catch2") ?? "none");
				Say("chapy", Wa2Stats.ChapterOf("5000") ?? "none");
				break;
			case "online":
				Say("link", await Wa2Vndb.Link(GoodToken));
				Say("linked", Wa2Vndb.Linked);
				Wa2Stats.OnScene("1001");                        // the first chapter start ever
				await Wa2Vndb.Flush();
				Wa2Stats.OnScene("2001");                        // another chapter: nothing more to say
				await Wa2Vndb.Flush();
				Wa2Stats.OnScene("1013"); Wa2Stats.OnScriptEnd();   // Introductory Chapter ends: not the end of the VN
				await Wa2Vndb.Flush();
				Wa2Stats.OnScene("2033"); Wa2Stats.OnScriptEnd();   // Closing Chapter ends: Finished
				await Wa2Vndb.Flush();
				Say("rate_before", Wa2Stats.RateState);
				Wa2Vndb.Rate(8);
				await Wa2Vndb.Flush();
				Say("rate_after", Wa2Stats.RateState);
				Wa2Stats.OnScene("3001"); Wa2Stats.OnScriptEnd();   // Coda ends: Finished is not sent twice
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				break;
			case "notnow":
				await Wa2Vndb.Link(GoodToken);
				Wa2Stats.OnScene("2033"); Wa2Stats.OnScriptEnd();
				await Wa2Vndb.Flush();
				Say("rate_before", Wa2Stats.RateState);
				Wa2Vndb.SkipRating();
				Say("rate_after", Wa2Stats.RateState);
				Wa2Stats.OnScene("3001"); Wa2Stats.OnScriptEnd();   // never asks again
				await Wa2Vndb.Flush();
				Say("rate_end", Wa2Stats.RateState);
				break;
			case "started":                                      // VNDB already has a start date: keep it
				await Wa2Vndb.Link(GoodToken);
				Wa2Stats.OnScene("1001");
				await Wa2Vndb.Flush();
				break;
			case "finished":                                     // already Finished on VNDB: do not set Playing
				await Wa2Vndb.Link(GoodToken);
				Wa2Stats.OnScene("1001");
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				break;
			case "offline-a":                                    // vndb.cfg exists (linked earlier), server is down
				Wa2Vndb.Init(E);
				Say("linked", Wa2Vndb.Linked);
				Say("ms_start", Event(() => Wa2Stats.OnScene("1001")));
				Say("ms_end", Event(() => { Wa2Stats.OnScene("2033"); Wa2Stats.OnScriptEnd(); }));
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				Say("note", Wa2Vndb.Note);
				break;
			case "offline-b":                                    // next run: same user folder, server up
				Wa2Vndb.Init(E);
				Say("queue_before", Wa2Vndb.QueueLength);
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				break;
			case "badtoken":
				Say("link_bad", await Wa2Vndb.Link("wrong-token"));
				Say("linked_bad", Wa2Vndb.Linked);
				Say("link_noperm", await Wa2Vndb.Link("readonly-token"));
				Say("linked_noperm", Wa2Vndb.Linked);
				Wa2Stats.OnScene("1001");
				Wa2Stats.OnScene("2033"); Wa2Stats.OnScriptEnd();
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				break;
			case "revoked":                                      // vndb.cfg holds a token VNDB no longer accepts
				Wa2Vndb.Init(E);
				Wa2Stats.OnScene("1001");
				await Wa2Vndb.Flush();
				Say("linked", Wa2Vndb.Linked);
				Say("queue", Wa2Vndb.QueueLength);
				Say("note", Wa2Vndb.Note);
				break;
			case "notoken":
				Wa2Vndb.Init(E);
				Say("linked", Wa2Vndb.Linked);
				Wa2Stats.OnScene("1001");
				Wa2Stats.OnScene("2033"); Wa2Stats.OnScriptEnd();
				Wa2Vndb.Rate(9);
				await Wa2Vndb.Flush();
				Say("queue", Wa2Vndb.QueueLength);
				break;
			case "shots":
				await Shots();
				break;
			case "unlink":
				await Wa2Vndb.Link(GoodToken);
				Wa2Vndb.Unlink();
				Say("linked", Wa2Vndb.Linked);
				Wa2Stats.OnScene("1001");
				await Wa2Vndb.Flush();
				break;
		}
	}

	// Pictures of the new screens (tools/stats/shots.py runs this on the off-screen display, with a fake VNDB
	// server and a seeded scratch user folder): --shots-dir=DIR
	private void Snap(string dir, string name)
	{
		DirAccess.MakeDirRecursiveAbsolute(dir);
		GetViewport().GetTexture().GetImage().SavePng(dir.PathJoin(name + ".png"));
		Say("shot", name);
	}

	private Wa2StatsPanel Panel() => E.GetChildren().OfType<Wa2StatsPanel>().FirstOrDefault();
	private static void Press(Node root, string name)
	{
		var b = root.FindChild(name, true, false) as BaseButton;
		if (b == null) { GD.Print("TEST: no button " + name); return; }
		b.EmitSignal(BaseButton.SignalName.ButtonDown);
		b.EmitSignal(BaseButton.SignalName.Pressed);
	}

	private async Task Shots()
	{
		string dir = Args.First(a => a.StartsWith("--shots-dir="))["--shots-dir=".Length..];
		for (int i = 0; i < 3600 && E.State != Wa2EngineMain.GameState.TITLE; i++) await Sleep(0.1);
		await Sleep(3);
		Say("state", E.State);
		E.UiMgr.OpenPhoneOptions();
		await Sleep(2);
		Snap(dir, "01-options-page4-extras");
		Wa2StatsPage.Open();
		await Sleep(1.5);
		Snap(dir, "02-stats-page-not-linked");
		Press(E.UiMgr.OptionsMenu, "link");
		await Sleep(1);
		Snap(dir, "03a-paste-box-empty");
		Panel().FindChildren("*", "LineEdit", true, false).Cast<LineEdit>().First().Text = GoodToken;
		await Sleep(0.5);
		Snap(dir, "03-paste-box");
		Press(Panel(), "ok");
		for (int i = 0; i < 100 && !Wa2Vndb.Linked; i++) await Sleep(0.1);
		await Sleep(1);
		Snap(dir, "04-stats-page-linked");
		E.Back();                                           // close Options
		await Sleep(2);
		// Rate prompt (title), as it appears after a chapter ends.
		Wa2Stats.SetRateState("pending");
		Wa2StatsPanel.OpenRating();
		await Sleep(1.5);
		Snap(dir, "05-rate-prompt");
		Press(Panel(), "notnow");
		await Sleep(0.5);
		E.UiMgr.OpenConfirm("Load this save?\nAre you sure?", "", true, () => { });    // the game's own Yes / No box, for the side-by-side
		await Sleep(1.5);
		Snap(dir, "07-reference-yes-no-box");
	}
}