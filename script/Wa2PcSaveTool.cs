using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

// Test/CLI entry for Wa2PcSaveFormat (headless: needs the game's scripts, nothing else):
//   godot --headless --path . -- --pcsave=pc2port --in=DIR --out=DIR
//       DIR/save_NN.sav, save_Q.sav (PC)  ->  OUT/savNN.sav, sav98.sav (port)
//   godot --headless --path . -- --pcsave=port2pc --in=DIR --out=DIR [--template=DIR|FILE] [--blank]
//       DIR/savNN.sav (port) -> OUT/save_NN.sav (PC). Template: DIR/save_NN.sav of the same slot, else FILE,
//       else a blank PC save; --blank ignores templates.
// One line per save on stdout: "pcsave: <tag> ok" or "pcsave: <tag> FAIL: <reason>". Exits 0 after the batch.
public static class Wa2PcSaveTool
{
	public static bool Run(Wa2EngineMain e)
	{
		var args = OS.GetCmdlineUserArgs();
		string A(string k) => args.FirstOrDefault(a => a.StartsWith(k))?[k.Length..];
		string mode = A("--pcsave=");
		if (mode == null) return false;
		string inDir = A("--in="), outDir = A("--out="), tpl = A("--template=");
		if (mode == "load") { _ = LoadTest(e, inDir); return true; }
		bool blank = args.Contains("--blank");
		DirAccess.MakeDirRecursiveAbsolute(outDir);
		byte[] Script(string n) => Wa2Resource.LoadFileBuffer(n + ".bnr");
		bool Has(string f) => Wa2Resource.FileDic.ContainsKey(f.ToLowerInvariant());
		int ok = 0, fail = 0;
		foreach (string f in DirAccess.GetFilesAt(inDir).OrderBy(x => x))
		{
			try
			{
				byte[] data = FileAccess.GetFileAsBytes(inDir.PathJoin(f));
				if (mode == "pc2port" && f.StartsWith("save_") && f.EndsWith(".sav"))
				{
					string tag = f[5..^4];
					byte[] port = Wa2PcSaveFormat.PcToPort(data, Script, Has);
					Write(outDir.PathJoin($"sav{(tag == "Q" ? "98" : tag)}.sav"), port);
					GD.Print($"pcsave: {tag} ok");
					ok++;
				}
				else if (mode == "port2pc" && f.StartsWith("sav") && !f.StartsWith("save") && f.EndsWith(".sav") && f.Length == 9)
				{
					string slot = f[3..5], tag = slot == "98" ? "Q" : slot;
					byte[] t = null;
					if (!blank && tpl != null)
					{
						string same = tpl.PathJoin($"save_{tag}.sav");
						t = FileAccess.FileExists(same) ? FileAccess.GetFileAsBytes(same) : FileAccess.FileExists(tpl) ? FileAccess.GetFileAsBytes(tpl) : null;
					}
					Write(outDir.PathJoin($"save_{tag}.sav"), Wa2PcSaveFormat.PortToPc(data, t, Script));
					GD.Print($"pcsave: {tag} ok{(t == null ? " (blank template)" : "")}");
					ok++;
				}
			}
			catch (Exception ex)
			{
				GD.Print($"pcsave: {f} FAIL: {ex.Message}");
				fail++;
			}
		}
		GD.Print($"pcsave: done {ok} ok, {fail} failed");
		e.GetTree().Quit(0);
		return true;
	}

	// --pcsave=load --in=DIR: put each DIR/savNN.sav in the save folder and load it through the game's own
	// loader (Wa2GameSav.LoadData), one line per save: what the engine ended up with.
	private static async System.Threading.Tasks.Task LoadTest(Wa2EngineMain e, string inDir)
	{
		async System.Threading.Tasks.Task Wait(double s) => await e.ToSignal(e.GetTree().CreateTimer(s), SceneTreeTimer.SignalName.Timeout);
		await Wait(1.0);
		int ok = 0, fail = 0;
		foreach (string f in DirAccess.GetFilesAt(inDir).OrderBy(x => x))
		{
			if (!f.StartsWith("sav") || f.StartsWith("save") || !f.EndsWith(".sav") || f.Length != 9) continue;
			int idx = int.Parse(f[3..5]);
			try
			{
				DirAccess.CopyAbsolute(inDir.PathJoin(f), e.SavPath + f);
				e.GameSav.LoadData(idx);
				await Wait(0.4);
				string text = (e.AdvMain.TextLabel.Text ?? "").Replace("\n", " ").Replace("\r", " ");
				GD.Print($"pcsave: load {f[3..5]} ok script={e.Script.ScriptName} pos={e.Script.ScriptPos} msg={e.CurMessageIdx} flags={string.Join(",", e.GameFlags)} choices={e.SelectItems.Count} chars={e.CharItems.Count} text={text}");
				ok++;
			}
			catch (Exception ex)
			{
				GD.Print($"pcsave: load {f[3..5]} FAIL: {ex.GetType().Name}: {ex.Message}");
				fail++;
			}
		}
		GD.Print($"pcsave: load done {ok} ok, {fail} failed");
		e.GetTree().Quit(0);
	}

	private static void Write(string path, byte[] data)
	{
		using var f = FileAccess.Open(path, FileAccess.ModeFlags.Write);
		f.StoreBuffer(data);
	}
}
