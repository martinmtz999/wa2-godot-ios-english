// Native conversion between the PC game's save_NN.sav (348,112 bytes, "PC v2 layout, VM 1.00") and this
// engine's own save format (Wa2GameSav.SaveData). No replay: the PC save already holds the script position,
// the flags, the screen state and the VM frame. Pure byte transforms, no Godot nodes (tests run them headless).
//
// PcToPort is adapted from arewhyand/white-album-2-mobile-port script/Wa2PcSaveImport.cs
// (Apache-2.0, SPDX-License-Identifier: Apache-2.0, see NOTICE): field offsets, validation and the flag
// registry layout are theirs; changed here to emit this engine's save layout (incl. the W2BL / W2SN trailers),
// to take the message number from the PC's shown-line field and to report why a save is not supported.
// PortToPc (the write direction) is new: the inverse of that mapping, written over a template PC save when one
// is given (a PC save from the same player: everything this file does not understand then stays as the PC
// wrote it) or over a built-in blank (zeros and the format constants). Research: port repo research/12.
//
// What is NOT carried either way (the PC format holds it, the port format does not, or the reverse): the PC
// heap-pointer object tables (0x134E0-0x16A00), stale sound buffers (0x20420-0x237A4), screen sprites, weather,
// backlog, nested script frames (a PC save made inside a called sub-scene is refused, not guessed).
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class Wa2PcSaveFormat
{
	public const int PcSize = 348112;
	private const int State = 0x110a0, Frame = 0x134e0, FrameSize = 53648;
	private const int LocalInts = 0x1d594, LocalFloats = 0x1dc14, LocalStride = 64;
	private const int ArgsAt = 0x1c190, ArgCountAt = 0x1d590, JumpsAt = 0x1e4a8, JumpSize = 532, JumpCountAt = 0x203d4;
	private const int NameAt = 0x203d8, NameAt2 = 0x20530, FunctionAt = 0x1c01c, PositionAt = 0x1c18c, LineAt = 0x1c050;
	private const int RegistryAt = 0x54cb4, ThumbAt = 0x58;
	private const string BacklogMagic = "W2BL", NamesMagic = "W2SN";

	private static readonly string[] FlagNames = [
		"FLG_00", "SubWait_timer", "SubWhiteIn_timer", "SubWhiteOut_timer", "FLG_章管理サブ",
		"FLG_かずさ本気度", "FLG_かずさ浮気度", "FLG_雪菜好意度", "FLG_小春好意度", "FLG_千晶好意度", "FLG_麻理好意度",
		"FLG_小春ルート消滅", "FLG_千晶ルート消滅", "FLG_麻理ルート消滅", "FLG_第２部03選択肢１", "FLG_第２部03選択肢２",
		"FLG_第２部13選択肢１", "FLG_第２部14選択肢１", "FLG_第２部15選択肢１", "FLG_第２部18選択肢１", "FLG_第３部05選択肢１",
		"FLG_第３部09選択肢１", "FLG_第３部13条件１", "FLG_第３部13選択肢１", "FLG_第３部13選択肢２", "FLG_第３部14選択肢１",
		"FLG_第３部15条件２", "FLG_第３部16条件３", "FLG_第３部16選択肢２"
	];

	// Format constants of the blank PC save (identical in all 79 real saves): offset -> bytes.
	private static readonly (int at, string hex)[] Constants = [
		(0x0, "02000000"), (0x110c4, "0000803f0000803f"), (0x110d4, "01000000"), (0x11104, "616d7000"),
		(0x112b0, "01000000"), (0x112b8, "02000100"), (0x11fa0, "ffffffffffffffffffffffff"),
		(0x134d4, "312e303004000000dc170400"), (0x13cec, "02000000"), (0x1c018, "04000000"),
		(0x20418, "0900000073637269"),
	];

	// ---------------------------------------------------------------------------------------------
	// PC -> port
	// ---------------------------------------------------------------------------------------------

	// readScript(name) = the .bnr bytes or null; hasResource(file) = does the picture exist.
	public static byte[] PcToPort(byte[] input, Func<string, byte[]> readScript, Func<string, bool> hasResource)
	{
		int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(offset, 4));
		int Setting(int index) => Read(State + index * 4);
		ReadOnlySpan<byte> Slice(int offset, int length) => input.AsSpan(offset, length);
		static InvalidDataException Invalid(string reason) => new(reason);

		if (input.Length != PcSize || Read(0) != 2 || !Slice(0x134d4, 4).SequenceEqual("1.00"u8) || Read(0x134d8) != 4)
			throw Invalid("not a PC v2 save (VM 1.00)");
		if (Slice(Frame + FrameSize, 4 * FrameSize).ContainsAnyExcept((byte)0))
			throw Invalid("nested script frames (saved inside a called sub-scene)");

		string script = CString(Slice(NameAt, 8));   // NUL-terminated; the PC leaves stale bytes after the NUL
		int position = Read(PositionAt), function = Read(FunctionAt);
		if (!Regex.IsMatch(script, @"\A[123][0-9]{3}(?:_[0-9]{3})?(?:_[0-9])?\z"))
			throw Invalid($"script name '{script}' not a main-game scene");
		if (function is not (131 or 209))
			throw Invalid($"save is at script function {function} (not a dialogue line or a choice)");
		byte[] code = readScript(script);
		if (code == null) throw Invalid($"script {script} not in the game files");
		if (position < 8 || position >= code.Length || position % 4 != 0 || !code.AsSpan(0, 4).SequenceEqual("LSCR"u8) ||
			BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(position - 8)) != 4 ||
			BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(position - 4)) != function)
			throw Invalid("saved position does not match the game scripts (other game version or translation)");

		int bg = Setting(6), bgType = Setting(11);
		string backdrop = bgType switch {
			1 => FormattableString.Invariant($"v{bg:000000}.tga"),
			2 => FormattableString.Invariant($"h{bg:000000}.tga"),
			_ => FormattableString.Invariant($"B{bg / 10:0000}{bg % 10}{Setting(19)}.tga")
		};
		if (!hasResource(backdrop)) throw Invalid($"picture {backdrop} not in the game files");

		int jumps = Read(JumpCountAt), args = Read(ArgCountAt), choices = Setting(412);
		if (jumps is < 0 or > 15 || args is < 0 or > 256 || choices is < 0 or > 3 || choices > 0 && args == 0)
			throw Invalid("invalid script state");
		int[] flags = ReadFlags(input);

		using var stream = new MemoryStream();
		using var output = new BinaryWriter(stream);
		var pcText = new Wa2Encoding();
		string Text(int offset, int length)
		{
			int terminator = Slice(offset, length).IndexOf((byte)0);
			// a copy: Wa2Encoding.GetChars ignores a start offset
			string t = pcText.GetString(Slice(offset, terminator >= 0 ? terminator : length).ToArray());
			// the English patch writes commas as '~' (Wa2Script.LoadText turns them back when it reads a script)
			return Wa2EngineMain.EnglishPatch ? t.Replace('~', ',') : t;
		}
		void Fields(params int[] values) { foreach (int value in values) output.Write(value); }
		void Fixed(byte[] bytes, int length)
		{
			// Wa2GameSav.SaveData cuts these fields the same way (Take(length)): the port's text fields are fixed size
			if (bytes.Length > length) bytes = bytes[..length];
			output.Write(bytes);
			output.Write(new byte[length - bytes.Length]);
		}

		for (int i = 0; i < 8; i++) output.Write((int)BinaryPrimitives.ReadUInt16LittleEndian(Slice(8 + 2 * i, 2)));
		for (int y = 0; y < 144; y++)
		for (int x = 0; x < 256; x++)
		{
			int pixel = ThumbAt + (y * 128 / 144 * 128 + x / 2) * 4;
			output.Write(input[pixel + 2]); output.Write(input[pixel + 1]); output.Write(input[pixel]);
		}

		Fixed(Encoding.ASCII.GetBytes(script), 8);
		Fields(Setting(2313), Setting(2314), Setting(2315), Setting(2316));   // year, month, day, day of week (this engine's order)
		Fixed(Encoding.Unicode.GetBytes(Text(State + 546, 1024)), 1024);
		Fixed(Encoding.Unicode.GetBytes(Text(State + 1572, 16)), 16);
		output.Write(position);
		Fields(flags);
		foreach (int locals in new[] { LocalInts, LocalFloats })
		for (int i = 0; i < 26; i++)
		{
			int offset = locals + i * LocalStride;
			if (Slice(offset + 4, LocalStride - 4).ContainsAnyExcept((byte)0))
				throw Invalid("unsupported nested local variables");
			output.Write(Read(offset));
		}
		output.Write(jumps);
		for (int i = 0; i < jumps; i++)
		{
			int start = JumpsAt + i * JumpSize;
			int count = Read(start + 4), end = Read(start + 12);
			if (count is < 0 or > 64 || end < 0 || end > code.Length)
				throw Invalid("a saved jump does not match the game scripts");
			for (int j = 0; j < count; j++)
			{
				int target = Read(start + 16 + j * 4);
				if (target < 0 || target > code.Length) throw Invalid("a saved jump does not match the game scripts");
			}
			Fields(Read(start), count, end, Read(start + 528));
			output.Write(Slice(start + 16, 512));
		}
		// The PC keeps a run of "empty" argument slots (all zero, or command 5 type 3 value 0) while it waits
		// at a line; this engine's VM has no arguments there (checked against the replay converter's saves in
		// all 68 lines both reach), so empty slots after the last used one are dropped. Empty ones before a used
		// one stay as (5,3,0,0,0).
		bool EmptyArg(int i) => !Slice(ArgsAt + i * 20, 20).ContainsAnyExcept((byte)0)
			|| (Read(ArgsAt + i * 20) == 5 && Read(ArgsAt + i * 20 + 4) == 3 && Read(ArgsAt + i * 20 + 8) == 0 && Read(ArgsAt + i * 20 + 12) == 0 && Read(ArgsAt + i * 20 + 16) == 0);
		// (at a choice the VM reads its last argument, ShowSelectMessage: nothing is dropped there)
		while (function == 131 && args > 0 && EmptyArg(args - 1)) args--;
		output.Write(args);
		for (int i = 0; i < args; i++)
		{
			int start = ArgsAt + i * 20;
			int command = Read(start), type = Read(start + 4), pointer = Read(start + 8);
			int real = Read(start + 12), value = Read(start + 16);
			if (command == 0 && type == 0 && pointer == 0 && real == 0 && value == 0) Fields(5, 3, 0, 0, 0);
			else if (pointer == 0 && command is 1 or 2 or 3 or 5 && type is 0 or 3 or 4) Fields(command, type, 0, value, real);
			else throw Invalid("unsupported script argument");
		}

		var characters = Enumerable.Range(0, 8).Where(i => Setting(48 + i) != 0).ToArray();
		output.Write(characters.Length);
		foreach (int i in characters)
		{
			int slot = Setting(76 + i);
			if (slot is < 0 or > 10) throw Invalid("invalid character position");
			Fields(slot, Setting(56 + i), Setting(64 + i));
		}
		output.Write(choices);
		for (int i = 0; i < choices; i++)
		{
			Fixed(Encoding.Unicode.GetBytes(Text(State + 1652 + i * 256, 256)), 64);
			Fields(input[State + 941 * 4 + i], input[State + 943 * 4 + i], input[State + 945 * 4 + i]);
		}
		Fields(Setting(19), Setting(1091), 0);
		Fixed(Encoding.Unicode.GetBytes(backdrop), 32);
		output.Write(Slice(State + 36, 8));
		output.Write((float)Setting(7)); output.Write((float)Setting(8));
		Fields(0, bgType, 0, 0, 0, 0);
		int music = Enumerable.Range(0, 4).FirstOrDefault(i => Setting(963 + i) != 0 && Setting(959 + i) >= 0, -1);
		if (music < 0) Fields(-1, 0, 255);
		else Fields(Setting(959 + music), Setting(967 + music), Setting(971 + music));
		// the message number: the PC's own field for the line it shows (set also for English inserted pages,
		// where the line field at 0x1C050 is 0)
		int shown = BinaryPrimitives.ReadUInt16LittleEndian(Slice(State + 544, 2));
		output.Write(function == 131 ? (Read(LineAt) != 0 ? Read(LineAt) : shown) : 0);
		output.Write(new byte[16]);
		Fields(BinaryPrimitives.ReadUInt16LittleEndian(Slice(State + 538, 2)), 2);
		output.Write(false);
		// the port VM has ten sound channels; the PC's extra audio channels are left out
		var sounds = Enumerable.Range(0, 10).Where(i => Setting(975 + i) != 0 && Setting(1007 + i) != 0).ToArray();
		output.Write(sounds.Length);
		foreach (int i in sounds)
		{
			Fields(i, Setting(991 + i), Setting(1023 + i));
			output.Write(true);
		}
		output.Write(Setting(409) != 0);
		output.Write(0); // no parent frames
		output.Write(Setting(956) != 0);
		Fields(0, 0);    // no transient sprites, no weather
		WriteTrailers(output, script);
		return stream.ToArray();
	}

	// The same two optional blocks Wa2GameSav.SaveData ends with: an empty backlog, then the full script names.
	private static void WriteTrailers(BinaryWriter output, string script)
	{
		output.Write(Encoding.ASCII.GetBytes(BacklogMagic)); output.Write(1u); output.Write(0u);
		long start = output.BaseStream.Position;
		output.Write(Encoding.ASCII.GetBytes(NamesMagic)); output.Write(1u); output.Write(1u);
		byte[] n = Encoding.UTF8.GetBytes(script);
		output.Write((uint)n.Length); output.Write(n);
		output.Write((uint)(output.BaseStream.Position - start));
		output.Write(Encoding.ASCII.GetBytes(NamesMagic));
	}

	private static int[] ReadFlags(byte[] input)
	{
		int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(offset, 4));
		var encoding = Encoding.GetEncoding(932);
		int offset = RegistryAt;
		if (Read(offset) != FlagNames.Length) throw new InvalidDataException("unknown variable registry");
		offset += 4;
		var flags = new int[FlagNames.Length];
		for (int i = 0; i < flags.Length; i++)
		{
			if (input.Length - offset < 4) throw new InvalidDataException("truncated variables");
			int length = Read(offset);
			offset += 4;
			if (length is < 1 or > 256 || length > input.Length - offset - 5 || input[offset + length - 1] != 0 ||
				input[offset + length] != 3 || encoding.GetString(input, offset, length - 1) != FlagNames[i])
				throw new InvalidDataException("unknown variable registry");
			flags[i] = Read(offset + length + 1);
			offset += length + 5;
		}
		if (offset != input.Length) throw new InvalidDataException("unexpected data at the end");
		return flags;
	}

	// ---------------------------------------------------------------------------------------------
	// port -> PC
	// ---------------------------------------------------------------------------------------------

	public sealed class PortSave
	{
		public int[] Date = new int[8];
		public byte[] Thumb;                       // 256x144 RGB
		public string ScriptName, Text, SpeakerName, BgPath, EffectMode;
		public int[] Calendar = new int[4];        // year, month, day, day of week
		public uint ScriptPos;
		public int[] Flags = new int[29], GloInts = new int[26], GloFloats = new int[26];   // floats as raw bits
		public List<(uint type, uint count, uint pos, int flag, byte[] arrays)> Jumps = new();
		public List<(int cmd, int val, int v0, int iv, int fv)> Args = new();
		public List<(int pos, int id, int no)> Chars = new();
		public List<(string text, int v1, int v2, int v3)> Selects = new();
		public int TimeMode, Label, BgFrame, BgType, CurMessageIdx, BgmId, BgmLoop, BgmVolume, Segment, ParseMode;
		public float ScaleX, ScaleY, OffsetX, OffsetY;
		public bool WaitKey, Novel, Ero;
		public List<(int ch, int id, int vol, bool loop)> Se = new();
		public int StackCount;
	}

	public static PortSave ParsePort(byte[] b)
	{
		var r = new BinaryReader(new MemoryStream(b));
		var p = new PortSave();
		for (int i = 0; i < 8; i++) p.Date[i] = r.ReadInt32();
		p.Thumb = r.ReadBytes(256 * 144 * 3);
		string Z(byte[] x, Encoding e) { int n = Array.IndexOf(x, (byte)0); return e.GetString(x, 0, n < 0 ? x.Length : n); }
		string U(byte[] x) { var s = Encoding.Unicode.GetString(x); int n = s.IndexOf('\0'); return n < 0 ? s : s[..n]; }
		p.ScriptName = Z(r.ReadBytes(8), Encoding.ASCII);
		for (int i = 0; i < 4; i++) p.Calendar[i] = r.ReadInt32();
		p.Text = U(r.ReadBytes(1024));
		p.SpeakerName = U(r.ReadBytes(16));
		p.ScriptPos = r.ReadUInt32();
		for (int i = 0; i < 29; i++) p.Flags[i] = r.ReadInt32();
		for (int i = 0; i < 26; i++) p.GloInts[i] = r.ReadInt32();
		for (int i = 0; i < 26; i++) p.GloFloats[i] = r.ReadInt32();
		int jumps = r.ReadInt32();
		if (jumps < 0 || jumps > 15) throw new InvalidDataException("port save: bad jump count");
		for (int i = 0; i < jumps; i++)
			p.Jumps.Add((r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadInt32(), r.ReadBytes(512)));
		int args = r.ReadInt32();
		if (args < 0 || args > 256) throw new InvalidDataException("port save: bad argument count");
		for (int i = 0; i < args; i++) p.Args.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
		int chars = r.ReadInt32();
		if (chars < 0 || chars > 8) throw new InvalidDataException("port save: bad character count");
		for (int i = 0; i < chars; i++) p.Chars.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
		int sel = r.ReadInt32();
		if (sel < 0 || sel > 3) throw new InvalidDataException("port save: bad choice count");
		for (int i = 0; i < sel; i++) p.Selects.Add((U(r.ReadBytes(64)), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
		p.TimeMode = r.ReadInt32(); p.Label = r.ReadInt32(); r.ReadInt32();
		p.BgPath = U(r.ReadBytes(32));
		p.ScaleX = r.ReadSingle(); p.ScaleY = r.ReadSingle(); p.OffsetX = r.ReadSingle(); p.OffsetY = r.ReadSingle();
		p.BgFrame = r.ReadInt32(); p.BgType = r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); r.ReadInt32();
		p.BgmId = r.ReadInt32(); p.BgmLoop = r.ReadInt32(); p.BgmVolume = r.ReadInt32();
		p.CurMessageIdx = r.ReadInt32();
		p.EffectMode = Z(r.ReadBytes(16), Encoding.ASCII);
		p.Segment = r.ReadInt32(); p.ParseMode = r.ReadInt32(); p.WaitKey = r.ReadByte() == 1;
		int se = r.ReadInt32();
		if (se < 0 || se > 16) throw new InvalidDataException("port save: bad sound count");
		for (int i = 0; i < se; i++) p.Se.Add((r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadByte() == 1));
		p.Novel = r.ReadByte() == 1;
		p.StackCount = r.ReadInt32();
		if (p.StackCount < 0 || p.StackCount > 64) throw new InvalidDataException("port save: bad script stack");
		// parent frames (a PC save has none we can use): not read; the writer refuses saves that have any
		if (p.StackCount == 0) p.Ero = r.ReadByte() == 1;
		return p;
	}

	// The script name in full when the save carries the W2SN trailer (the fixed field holds 8 characters).
	public static string FullScriptName(byte[] b, string fixedName)
	{
		if (b.Length < 16) return fixedName;
		try
		{
			uint len = BitConverter.ToUInt32(b, b.Length - 8);
			if (Encoding.ASCII.GetString(b, b.Length - 4, 4) != NamesMagic || len + 8 > b.Length) return fixedName;
			int at = b.Length - 8 - (int)len;
			if (Encoding.ASCII.GetString(b, at, 4) != NamesMagic || BitConverter.ToUInt32(b, at + 4) != 1) return fixedName;
			uint count = BitConverter.ToUInt32(b, at + 8);
			if (count < 1) return fixedName;
			uint n = BitConverter.ToUInt32(b, at + 12);
			string name = Encoding.UTF8.GetString(b, at + 16, (int)n);
			return name.StartsWith(fixedName, StringComparison.OrdinalIgnoreCase) ? name : fixedName;
		}
		catch (Exception) { return fixedName; }
	}

	// A port save and a PC save show the same moment: same date, scene, script position (used to tell "already
	// in sync" from "changed" when no sync history exists, and to keep a PC thumbnail unchanged).
	public static string PortKey(byte[] port)
	{
		var p = ParsePort(port);
		return string.Join(",", p.Date) + "|" + FullScriptName(port, p.ScriptName) + "|" + p.ScriptPos;
	}

	public static string PcKey(byte[] pc)
	{
		string name = CString(pc.AsSpan(NameAt, 8));
		var d = Enumerable.Range(0, 8).Select(i => (int)BinaryPrimitives.ReadUInt16LittleEndian(pc.AsSpan(8 + 2 * i, 2)));
		return string.Join(",", d) + "|" + name + "|" + BinaryPrimitives.ReadInt32LittleEndian(pc.AsSpan(PositionAt, 4));
	}

	private static bool TemplateArgsEmpty(byte[] pc)
	{
		int n = BinaryPrimitives.ReadInt32LittleEndian(pc.AsSpan(ArgCountAt, 4));
		if (n < 0 || n > 256) return false;
		for (int i = 0; i < n; i++)
		{
			var a = pc.AsSpan(ArgsAt + i * 20, 20);
			bool zero = !a.ContainsAnyExcept((byte)0);
			bool five3 = BinaryPrimitives.ReadInt32LittleEndian(a) == 5 && BinaryPrimitives.ReadInt32LittleEndian(a[4..]) == 3 && !a[8..].ContainsAnyExcept((byte)0);
			if (!zero && !five3) return false;
		}
		return true;
	}

	private static string CString(ReadOnlySpan<byte> b)
	{
		int n = b.IndexOf((byte)0);
		return Encoding.ASCII.GetString(n < 0 ? b : b[..n]);
	}

	public static byte[] BlankPc()
	{
		var pc = new byte[PcSize];
		foreach (var (at, hex) in Constants) Convert.FromHexString(hex).CopyTo(pc, at);
		BinaryPrimitives.WriteInt32LittleEndian(pc.AsSpan(State + 959 * 4), -1);   // no music
		return pc;
	}

	// Thrown message says why a port save cannot be written as a PC save.
	public static byte[] PortToPc(byte[] port, byte[] template, Func<string, byte[]> readScript)
	{
		var p = ParsePort(port);
		if (p.StackCount != 0) throw new InvalidDataException("save is inside a called sub-scene");
		string script = FullScriptName(port, p.ScriptName);
		if (!Regex.IsMatch(script, @"\A[123][0-9]{3}(?:_[0-9]{3})?(?:_[0-9])?\z") || Encoding.ASCII.GetByteCount(script) > 8)
			throw new InvalidDataException($"scene '{script}' cannot be stored in a PC save");
		byte[] code = readScript(script);
		int function = p.Selects.Count > 0 ? 209 : 131;
		if (code == null || p.ScriptPos < 8 || p.ScriptPos >= code.Length || p.ScriptPos % 4 != 0 ||
			BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan((int)p.ScriptPos - 8)) != 4 ||
			BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan((int)p.ScriptPos - 4)) != function)
			throw new InvalidDataException("saved position is not at a dialogue line or choice of the game script");

		bool haveTemplate = template != null && template.Length == PcSize && template.AsSpan(0, 4).SequenceEqual(new byte[] { 2, 0, 0, 0 });
		byte[] pc = haveTemplate ? (byte[])template.Clone() : BlankPc();
		// the template's thumbnail is the real PC one: keep it when the template is the same moment
		bool sameMoment = haveTemplate && PcKey(template) == string.Join(",", p.Date) + "|" + script + "|" + p.ScriptPos;
		var enc = new Wa2Encoding();
		void W32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(pc.AsSpan(at, 4), v);
		void W16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(pc.AsSpan(at, 2), (ushort)v);
		void Zero(int at, int len) => Array.Clear(pc, at, len);
		// The port's fixed text fields cut long text (name 8 characters, choice 32): when the template holds the full
		// text and ours is only its cut-off start, the template's is kept.
		string Dec(int at, int cap)
		{
			int n = Array.IndexOf(pc, (byte)0, at, cap); if (n < 0) n = at + cap;
			string t = enc.GetString(pc[at..n]);
			return Wa2EngineMain.EnglishPatch ? t.Replace('~', ',') : t;
		}
		bool CutOf(int at, int cap, string s, int limitChars) => haveTemplate && s != null && s.Length >= limitChars && Dec(at, cap).StartsWith(s);
		void Str(int at, int cap, string s)
		{
			if (Wa2EngineMain.EnglishPatch) s = (s ?? "").Replace(',', '~');   // the PC's English text has no commas
			byte[] bytes = enc.GetBytes(s ?? "");
			if (bytes.Length > cap - 1) bytes = bytes[..(cap - 1)];
			Zero(at, cap);
			bytes.CopyTo(pc, at);
		}

		// header: date, first sentence (the first 24 bytes of the text, then an ellipsis if there is more: as the
		// PC makes it), thumbnail
		for (int i = 0; i < 8; i++) W16(8 + 2 * i, p.Date[i]);
		string line = p.Text ?? "";
		Zero(0x18, 0x40);
		{
			byte[] all = enc.GetBytes(Wa2EngineMain.EnglishPatch ? line.Replace(',', '~') : line);
			// the PC's preview leaves out a leading ellipsis ("………" shows as "……")
			if (all.Length >= 2 && all[0] == 0x81 && all[1] == 0x63) all = all[2..];
			int cut = Math.Min(all.Length, 24);
			// do not cut a two-byte character in half (lead bytes 0x81-0x9F, 0xE0-0xFC)
			if (cut < all.Length && cut > 0)
			{
				int k = 0; while (k < cut) k += (all[k] is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC) ? 2 : 1;
				if (k > cut) cut--;
			}
			Array.Copy(all, 0, pc, 0x18, cut);
			if (cut < all.Length) { pc[0x18 + cut] = 0x81; pc[0x18 + cut + 1] = 0x63; }
		}
		if (!sameMoment)
			for (int y = 0; y < 128; y++)
			for (int x = 0; x < 128; x++)
			{
				// 256x144 -> 128x128: average the 2x(1..2) source pixels covering the target pixel
				int y0 = y * 144 / 128, y1 = Math.Min(143, y0 + 1), r = 0, g = 0, bl = 0, n = 0;
				foreach (int yy in new[] { y0, y1 }) foreach (int xx in new[] { x * 2, x * 2 + 1 })
				{
					int s = (yy * 256 + xx) * 3; r += p.Thumb[s]; g += p.Thumb[s + 1]; bl += p.Thumb[s + 2]; n++;
				}
				int d = ThumbAt + (y * 128 + x) * 4;
				pc[d] = (byte)(bl / n); pc[d + 1] = (byte)(g / n); pc[d + 2] = (byte)(r / n); pc[d + 3] = 0xff;
			}

		// screen state block
		int S(int i) => State + i * 4;
		W32(S(2313), p.Calendar[0]); W32(S(2314), p.Calendar[1]); W32(S(2315), p.Calendar[2]); W32(S(2316), p.Calendar[3]);
		Str(State + 546, 1020, line);
		// the message number the PC shows / its line field: kept as the template had them when it is the same moment
		// (English inserted pages: line field 0, shown number set)
		if (!sameMoment) { W16(State + 544, p.CurMessageIdx); }
		W16(State + 538, p.Segment);
		if (!CutOf(State + 1572, 16, p.SpeakerName, 8)) Str(State + 1572, 16, p.SpeakerName);
		var (bg, bgType, tm) = ParseBackdrop(p.BgPath);
		W32(S(6), bg); W32(S(11), bgType); W32(S(19), p.TimeMode); W32(S(1091), p.Label);
		BitConverter.GetBytes(p.ScaleX).CopyTo(pc, State + 36); BitConverter.GetBytes(p.ScaleY).CopyTo(pc, State + 40);
		W32(S(7), (int)p.OffsetX); W32(S(8), (int)p.OffsetY);
		for (int i = 0; i < 8; i++) { W32(S(48 + i), 0); W32(S(56 + i), 0); W32(S(64 + i), 0); W32(S(76 + i), 0); }
		for (int i = 0; i < p.Chars.Count && i < 8; i++)
		{
			W32(S(48 + i), 1); W32(S(76 + i), p.Chars[i].pos); W32(S(56 + i), p.Chars[i].id); W32(S(64 + i), p.Chars[i].no);
		}
		W32(S(412), p.Selects.Count);
		// unused choice slots keep whatever the template has (the PC leaves stale text there; the count says it is unused)
		for (int i = 0; i < p.Selects.Count; i++)
		{
			if (!CutOf(State + 1652 + i * 256, 256, p.Selects[i].text, 31))
			{
				Zero(State + 1652 + i * 256, 256);
				Str(State + 1652 + i * 256, 256, p.Selects[i].text);
			}
			pc[State + 941 * 4 + i] = (byte)p.Selects[i].v1; pc[State + 943 * 4 + i] = (byte)p.Selects[i].v2; pc[State + 945 * 4 + i] = (byte)p.Selects[i].v3;
		}
		for (int i = 0; i < 4; i++) { W32(S(959 + i), -1); W32(S(963 + i), 0); W32(S(967 + i), 0); W32(S(971 + i), 0); }
		if (p.BgmId >= 0) { W32(S(959), p.BgmId); W32(S(963), 1); W32(S(967), p.BgmLoop); W32(S(971), p.BgmVolume); }
		for (int i = 0; i < 10; i++) { W32(S(975 + i), 0); W32(S(991 + i), 0); W32(S(1007 + i), 0); W32(S(1023 + i), 0); }
		foreach (var s in p.Se)
			if (s.ch >= 0 && s.ch < 10) { W32(S(975 + s.ch), 1); W32(S(1007 + s.ch), 1); W32(S(991 + s.ch), s.id); W32(S(1023 + s.ch), s.vol); }
		// yes/no fields: the PC keeps odd non-zero values (a counter, not 1) in some; rewrite only when the meaning differs
		void SetFlag(int index, bool on) { if ((BinaryPrimitives.ReadInt32LittleEndian(pc.AsSpan(S(index), 4)) != 0) != on) W32(S(index), on ? 1 : 0); }
		SetFlag(409, p.Novel); SetFlag(956, p.Ero);

		// VM frame
		W32(FunctionAt, function);
		if (!sameMoment) W32(LineAt, function == 131 ? p.CurMessageIdx : 0);
		W32(PositionAt, (int)p.ScriptPos);
		// the name buffers are NUL-terminated strings; the PC leaves stale bytes after the NUL, so only the string is written
		byte[] nameBytes = Encoding.ASCII.GetBytes(script);
		nameBytes.CopyTo(pc, NameAt); pc[NameAt + nameBytes.Length] = 0;
		nameBytes.CopyTo(pc, NameAt2); pc[NameAt2 + nameBytes.Length] = 0;
		// no arguments in the port save: keep the PC's own run of empty slots when the template has one
		bool keepArgs = haveTemplate && p.Args.Count == 0 && TemplateArgsEmpty(pc);
		byte[] oldArgs = pc.AsSpan(ArgsAt, 256 * 20).ToArray();
		if (!keepArgs)
		{
			// (slots after the old count are stale bytes of the PC: left alone)
			int oldCount = Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(pc.AsSpan(ArgCountAt, 4)), 0, 256);
			Zero(ArgsAt, Math.Max(oldCount, p.Args.Count) * 20); W32(ArgCountAt, p.Args.Count);
		}
		for (int i = 0; i < p.Args.Count && i < 256; i++)
		{
			var a = p.Args[i];
			if (a.cmd == 5 && a.val == 3 && a.v0 == 0 && a.iv == 0 && a.fv == 0)
			{
				// an empty slot: all zeros or (5,3,0,0,0) on the PC, the port cannot tell; keep what the template had there
				var oa = oldArgs.AsSpan(i * 20, 20);
				bool five3 = BinaryPrimitives.ReadInt32LittleEndian(oa) == 5 && BinaryPrimitives.ReadInt32LittleEndian(oa[4..]) == 3 && !oa[8..].ContainsAnyExcept((byte)0);
				if (haveTemplate && five3 && !keepArgs) oa.CopyTo(pc.AsSpan(ArgsAt + i * 20, 20));
				continue;
			}
			int at = ArgsAt + i * 20;
			W32(at, a.cmd); W32(at + 4, a.val); W32(at + 8, 0); W32(at + 12, a.fv); W32(at + 16, a.iv);
		}
		for (int i = 0; i < 26; i++)
		{
			Zero(LocalInts + i * LocalStride, LocalStride); W32(LocalInts + i * LocalStride, p.GloInts[i]);
			Zero(LocalFloats + i * LocalStride, LocalStride); W32(LocalFloats + i * LocalStride, p.GloFloats[i]);
		}
		W32(JumpCountAt, p.Jumps.Count);
		for (int i = 0; i < p.Jumps.Count && i < 15; i++)
		{
			var j = p.Jumps[i];
			int at = JumpsAt + i * JumpSize;
			Zero(at, JumpSize);
			W32(at, (int)j.type); W32(at + 4, (int)j.count); W32(at + 12, (int)j.pos); W32(at + 528, j.flag);
			j.arrays.CopyTo(pc, at + 16);
		}
		// no nested frames (a template taken inside a sub-scene must not leak its frames into this save)
		Zero(Frame + FrameSize, 4 * FrameSize);

		// flag registry, same layout the reader checks
		var cp = Encoding.GetEncoding(932);
		int o = RegistryAt;
		W32(o, FlagNames.Length); o += 4;
		Zero(RegistryAt + 4, PcSize - RegistryAt - 4);
		for (int i = 0; i < FlagNames.Length; i++)
		{
			byte[] name = cp.GetBytes(FlagNames[i]);
			W32(o, name.Length + 1); o += 4;
			name.CopyTo(pc, o); o += name.Length + 1;
			pc[o - 1 + 0] = 0;
			pc[o] = 3; o += 1;
			W32(o, p.Flags[i]); o += 4;
		}
		if (o != PcSize) throw new InvalidDataException("PC variable registry has an unexpected size");
		return pc;
	}

	// "B0010100.tga" / "v000123.tga" / "h000123.tga" -> (picture number, type, time-of-day digit); the inverse of PcToPort
	private static (int bg, int type, int tm) ParseBackdrop(string path)
	{
		if (string.IsNullOrEmpty(path)) return (0, 0, 0);
		string f = path.ToLowerInvariant().Replace(".tga", "");
		if (f.Length == 7 && (f[0] == 'v' || f[0] == 'h') && int.TryParse(f[1..], out int n)) return (n, f[0] == 'v' ? 1 : 2, 0);
		if (f.Length == 7 && f[0] == 'b' && int.TryParse(f[1..5], out int a) && int.TryParse(f.Substring(5, 1), out int b) && int.TryParse(f.Substring(6, 1), out int t))
			return (a * 10 + b, 0, t);
		return (0, 0, 0);
	}
}
