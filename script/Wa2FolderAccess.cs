using Godot;
using System;
using System.Runtime.InteropServices;

// iOS side of the iCloud Drive save sync (Wa2PcSync folder transport). The player picks the folder
// "WA2 Sync" in iCloud Drive once (Options -> OPTION 4 -> Sync Folder); the bookmark of that folder is
// kept in user://pcsync-folder.bookmark, and every sync resolves it, starts security-scoped access,
// uses the path with plain file calls, and stops access again. A folder picked with
// UIDocumentPickerViewController needs no iCloud entitlement and works for a free-Apple-ID sideload
// (Apple, "Providing access to directories").
// Everything goes through the Objective-C runtime (same pattern as Wa2Feel.cs): no plugin, no extra
// build step. The picker's delegate is a small ObjC class made at run time whose two methods are
// [UnmanagedCallersOnly] functions. Any failure only logs and leaves sync as it was. Not testable on
// Linux: on other platforms every call here does nothing.
public static class Wa2FolderAccess
{
	private const string Objc = "/usr/lib/libobjc.A.dylib";
	[DllImport(Objc)] private static extern IntPtr objc_getClass(string name);
	[DllImport(Objc)] private static extern IntPtr objc_getProtocol(string name);
	[DllImport(Objc)] private static extern IntPtr sel_registerName(string name);
	[DllImport(Objc)] private static extern IntPtr objc_allocateClassPair(IntPtr super, string name, UIntPtr extra);
	[DllImport(Objc)] private static extern void objc_registerClassPair(IntPtr cls);
	[DllImport(Objc)] private static extern byte class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);
	[DllImport(Objc)] private static extern byte class_addProtocol(IntPtr cls, IntPtr proto);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s, IntPtr a);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s, [MarshalAs(UnmanagedType.LPUTF8Str)] string a);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr r, IntPtr s, IntPtr a, byte b, IntPtr c);          // presentViewController:animated:completion:
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgInit2(IntPtr r, IntPtr s, IntPtr a, UIntPtr b);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgBytes(IntPtr r, IntPtr s, IntPtr bytes, UIntPtr len);      // dataWithBytes:length:
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgBookmark(IntPtr r, IntPtr s, UIntPtr opts, IntPtr keys, IntPtr rel, IntPtr err);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgResolve(IntPtr r, IntPtr s, IntPtr data, UIntPtr opts, IntPtr rel, ref byte stale, IntPtr err);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgUrlErr(IntPtr r, IntPtr s, IntPtr url, IntPtr err);        // startDownloadingUbiquitousItemAtURL:error: (BOOL result ignored)
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern byte MsgBool(IntPtr r, IntPtr s);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern UIntPtr MsgLen(IntPtr r, IntPtr s);
	[DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr dlopen(string path, int mode);
	// [DEBUG-pick] helpers
	[DllImport(Objc)] private static extern IntPtr sel_getName(IntPtr sel);
	[DllImport(Objc)] private static extern IntPtr object_getClassName(IntPtr obj);
	[DllImport(Objc)] private static extern IntPtr class_getInstanceMethod(IntPtr cls, IntPtr sel);
	[DllImport(Objc)] private static extern IntPtr method_getImplementation(IntPtr m);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern byte MsgRs(IntPtr r, IntPtr s, IntPtr a);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern void MsgSetByte(IntPtr r, IntPtr s, byte v);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern double MsgDouble(IntPtr r, IntPtr s);
	[DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr dlsym(IntPtr h, string name);
	[DllImport(Objc, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgInitCopy(IntPtr r, IntPtr s, IntPtr a, byte b);
	private static bool _probeOnly;
	public static bool PickerUp;
	private static IntPtr _picker;
	private static readonly System.Collections.Generic.HashSet<string> _seenSel = new();
	public static void Dbg(string s)
	{
		try
		{
			string p = "user://boot.log"; string prev = "";
			if (FileAccess.FileExists(p)) { using var r = FileAccess.Open(p, FileAccess.ModeFlags.Read); if (r != null) prev = r.GetAsText(); }
			using var f = FileAccess.Open(p, FileAccess.ModeFlags.Write);
			if (f != null) f.StoreString(prev + $"[{Time.GetTicksMsec()}] [DEBUG-pick] {s}\n");
		}
		catch { }
	}
	private static string CN(IntPtr o) => o == IntPtr.Zero ? "nil" : Marshal.PtrToStringUTF8(object_getClassName(o));
	private static int Cnt(IntPtr arr) => arr == IntPtr.Zero ? 0 : (int)(ulong)MsgLen(arr, S("count"));
	private static string Grs(IntPtr view)
	{
		if (view == IntPtr.Zero) return "nil";
		IntPtr a = Msg(view, S("gestureRecognizers")); int n = Cnt(a); var sb = new System.Text.StringBuilder();
		for (int i = 0; i < n; i++) sb.Append(CN(Msg(a, S("objectAtIndex:"), (IntPtr)i))).Append(',');
		return n + "[" + sb + "]";
	}
	private static void DumpState(string tag)
	{
		try
		{
			IntPtr app = Msg(objc_getClass("UIApplication"), S("sharedApplication"));
			IntPtr wins = Msg(app, S("windows")); int n = Cnt(wins);
			Dbg($"{tag}: windows={n} keyWindow={CN(Msg(app, S("keyWindow")))}");
			for (int i = 0; i < n; i++)
			{
				IntPtr w = Msg(wins, S("objectAtIndex:"), (IntPtr)i);
				IntPtr rvc = Msg(w, S("rootViewController"));
				Dbg($"{tag}: win[{i}] {CN(w)} level={MsgDouble(w, S("windowLevel"))} hidden={MsgBool(w, S("isHidden"))} rootVC={CN(rvc)} presented={CN(Msg(rvc, S("presentedViewController")))} winGRs={Grs(w)} rootViewGRs={Grs(Msg(rvc, S("view")))}");
			}
			Dbg($"{tag}: top={CN(TopViewController())}");
			if (_picker != IntPtr.Zero)
			{
				IntPtr pv = Msg(_picker, S("view"));
				Dbg($"{tag}: picker delegateIsOurs={Msg(_picker, S("delegate")) == _delegate} presentingVC={CN(Msg(_picker, S("presentingViewController")))} viewWindow={CN(Msg(pv, S("window")))} beingPresented={MsgBool(_picker, S("isBeingPresented"))} beingDismissed={MsgBool(_picker, S("isBeingDismissed"))} style={(long)Msg(_picker, S("modalPresentationStyle"))} pickerGRs={Grs(pv)}");
			}
		}
		catch (Exception ex) { Dbg(tag + ": dump failed " + ex.Message); }
	}

	private static IntPtr S(string n) => sel_registerName(n);
	private static IntPtr Str(string s) => Msg(objc_getClass("NSString"), S("stringWithUTF8String:"), s);
	private static string FromStr(IntPtr nsstr) => nsstr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Msg(nsstr, S("UTF8String")));

	public static bool Available => OS.GetName() == "iOS";
	private static string BookmarkPath => OS.GetUserDataDir().PathJoin("pcsync-folder.bookmark");
	public static bool HasBookmark => Available && FileAccess.FileExists(BookmarkPath);

	// Shown after a pick, and in the Options details box.
	public static string PickedName = "";
	public static Action OnPicked;
	private static IntPtr _delegate, _scopedUrl;

	// ---- picking ----
	public static void Pick()
	{
		var e = Wa2EngineMain.Engine;
		if (!Available) { e?.BootLog("SyncFolder: picking only works on the iPhone"); return; }
		try
		{
			EnsureDelegateClass();
			IntPtr picker;
			dlopen("/System/Library/Frameworks/UniformTypeIdentifiers.framework/UniformTypeIdentifiers", 2);
			IntPtr utType = objc_getClass("UTType");
			IntPtr pickerCls = objc_getClass("UIDocumentPickerViewController");
			string variant = "0";   // [DEBUG-pick] user://pickvariant.txt selects an experiment
			if (FileAccess.FileExists("user://pickvariant.txt")) { using var vf = FileAccess.Open("user://pickvariant.txt", FileAccess.ModeFlags.Read); variant = vf.GetAsText().Trim(); }
			Dbg($"Pick start variant={variant} ios={OS.GetVersion()} utType={utType != IntPtr.Zero} pickerCls={pickerCls != IntPtr.Zero} delegateClass={CN(_delegate)} respondsDidPick={MsgRs(_delegate, S("respondsToSelector:"), S("documentPicker:didPickDocumentsAtURLs:"))} respondsCancel={MsgRs(_delegate, S("respondsToSelector:"), S("documentPickerWasCancelled:"))}");
			DumpState("before");
			if (variant == "2")
			{
				IntPtr types2 = Msg(objc_getClass("NSArray"), S("arrayWithObject:"), Str("public.folder"));
				picker = MsgInit2(Msg(pickerCls, S("alloc")), S("initWithDocumentTypes:inMode:"), types2, (UIntPtr)1);   // 1 = UIDocumentPickerModeOpen
			}
			else if (utType != IntPtr.Zero)      // iOS 14+: open content type "public.folder"
			{
				IntPtr folder = Msg(utType, S("typeWithIdentifier:"), Str("public.folder"));
				IntPtr item = Msg(utType, S("typeWithIdentifier:"), Str("public.item"));
				if (variant == "5")   // Apple's own UTTypeFolder constant
				{
					IntPtr lib = dlopen("/System/Library/Frameworks/UniformTypeIdentifiers.framework/UniformTypeIdentifiers", 2);
					IntPtr sym = dlsym(lib, "UTTypeFolder");
					if (sym != IntPtr.Zero) folder = Marshal.ReadIntPtr(sym);
					Dbg("UTTypeFolder symbol=" + (sym != IntPtr.Zero));
				}
				IntPtr types = (variant == "7" || variant == "9") ? Msg(objc_getClass("NSArray"), S("arrayWithObject:"), item)
					: (variant == "8") ? Msg(Msg(objc_getClass("NSArray"), S("arrayWithObject:"), folder), S("arrayByAddingObject:"), item)
					: Msg(objc_getClass("NSArray"), S("arrayWithObject:"), folder);
				_probeOnly = variant == "7" || variant == "8" || variant == "9" || variant == "10";
				Dbg($"types: folderClass={CN(folder)} folderId={FromStr(Msg(folder, S("identifier")))} typesDesc={FromStr(Msg(types, S("description"))).Replace('\n', ' ')}");
				if (variant == "9" || variant == "10")   // diagnostic: copy mode (no in-place access needed)
					picker = MsgInitCopy(Msg(pickerCls, S("alloc")), S("initForOpeningContentTypes:asCopy:"), types, 1);
				else
					picker = Msg(Msg(pickerCls, S("alloc")), S("initForOpeningContentTypes:"), types);
			}
			else                            // iOS 13: the older initialiser, mode 0 = open
			{
				IntPtr types = Msg(objc_getClass("NSArray"), S("arrayWithObject:"), Str("public.folder"));
				picker = MsgInit2(Msg(pickerCls, S("alloc")), S("initWithDocumentTypes:inMode:"), types, UIntPtr.Zero);
			}
			Msg(picker, S("setDelegate:"), _delegate);
			_picker = picker;
			if (variant == "1") { MsgSetByte(picker, S("setAllowsMultipleSelection:"), 0); MsgSetByte(picker, S("setShouldShowFileExtensions:"), 1); }
			if (variant == "3" || variant == "4") Msg(picker, S("setModalPresentationStyle:"), (IntPtr)0);   // fullScreen
			IntPtr top = TopViewController();
			if (top == IntPtr.Zero) { e?.BootLog("SyncFolder: no view controller to show the picker"); return; }
			Dbg($"picker={CN(picker)} delegateReadback={Msg(picker, S("delegate")) == _delegate} top={CN(top)}");
			PickerUp = true;
			if (GodotObject.IsInstanceValid(Wa2PickProbe.Inst) == false) { Wa2PickProbe.Inst = new Wa2PickProbe { Name = "Wa2PickProbe" }; ((SceneTree)Godot.Engine.GetMainLoop()).Root.AddChild(Wa2PickProbe.Inst); }
			Msg(top, S("presentViewController:animated:completion:"), picker, (byte)(variant == "4" ? 0 : 1), IntPtr.Zero);
			Dbg("presented, call returned");
			foreach (double t in new[] { 0.5, 2.0, 5.0 })
			{
				string tag = "t+" + t + "s";
				((SceneTree)Godot.Engine.GetMainLoop()).CreateTimer(t).Timeout += () => DumpState(tag);
			}
		}
		catch (Exception ex) { e?.BootLog("SyncFolder: picker failed: " + ex.Message); }
	}

	private static IntPtr TopViewController()
	{
		IntPtr app = Msg(objc_getClass("UIApplication"), S("sharedApplication"));
		IntPtr win = Msg(app, S("keyWindow"));
		if (win == IntPtr.Zero) win = Msg(Msg(app, S("windows")), S("firstObject"));
		IntPtr vc = win == IntPtr.Zero ? IntPtr.Zero : Msg(win, S("rootViewController"));
		for (int i = 0; i < 8 && vc != IntPtr.Zero; i++)
		{
			IntPtr next = Msg(vc, S("presentedViewController"));
			if (next == IntPtr.Zero) break;
			vc = next;
		}
		return vc;
	}

	private static unsafe void EnsureDelegateClass()
	{
		if (_delegate != IntPtr.Zero) return;
		IntPtr cls = objc_getClass("Wa2FolderPickerDelegate");
		if (cls == IntPtr.Zero)
		{
			cls = objc_allocateClassPair(objc_getClass("NSObject"), "Wa2FolderPickerDelegate", UIntPtr.Zero);
			class_addMethod(cls, S("documentPicker:didPickDocumentsAtURLs:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidPick, "v@:@@");
			class_addMethod(cls, S("documentPickerWasCancelled:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)&Cancelled, "v@:@");
			class_addMethod(cls, S("documentPicker:didPickDocumentAtURL:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, void>)&DidPickOne, "v@:@@");   // [DEBUG-pick]
			class_addMethod(cls, S("respondsToSelector:"), (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)&RespondsTo, "B@::");   // [DEBUG-pick]
			IntPtr proto = objc_getProtocol("UIDocumentPickerDelegate");
			Dbg($"delegate class made, protocol found={proto != IntPtr.Zero}");
			if (proto != IntPtr.Zero) class_addProtocol(cls, proto);
			objc_registerClassPair(cls);
		}
		_delegate = Msg(Msg(cls, S("alloc")), S("init"));
		Msg(_delegate, S("retain"));            // the picker only keeps a weak reference to its delegate
	}

	[UnmanagedCallersOnly]
	private static void Cancelled(IntPtr self, IntPtr sel, IntPtr picker) { PickerUp = false; Dbg("delegate: documentPickerWasCancelled called"); }

	[UnmanagedCallersOnly]
	private static void DidPickOne(IntPtr self, IntPtr sel, IntPtr picker, IntPtr url)   // [DEBUG-pick]
	{
		PickerUp = false; Dbg("delegate: LEGACY didPickDocumentAtURL called");
		DidPickInner(Msg(objc_getClass("NSArray"), S("arrayWithObject:"), url));
	}

	[UnmanagedCallersOnly]
	private static unsafe byte RespondsTo(IntPtr self, IntPtr sel, IntPtr asked)   // [DEBUG-pick]
	{
		try
		{
			string n = Marshal.PtrToStringUTF8(sel_getName(asked));
			if (_seenSel.Count < 80 && _seenSel.Add(n)) Dbg("UIKit asked respondsToSelector: " + n);
			IntPtr imp = method_getImplementation(class_getInstanceMethod(objc_getClass("NSObject"), sel));
			return ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, byte>)imp)(self, sel, asked);
		}
		catch (Exception) { return 0; }
	}

	[UnmanagedCallersOnly]
	private static void DidPick(IntPtr self, IntPtr sel, IntPtr picker, IntPtr urls)
	{
		PickerUp = false; Dbg("delegate: didPickDocumentsAtURLs called");
		DidPickInner(urls);
	}

	private static void DidPickInner(IntPtr urls)
	{
		var e = Wa2EngineMain.Engine;
		Dbg($"DidPick engineNull={e == null} urlsCount={Cnt(urls)} first={FromStr(Msg(Msg(urls, S("firstObject")), S("path")))}");
		if (_probeOnly)
		{
			try
			{
				for (int i = 0; i < Cnt(urls) && i < 5; i++)
				{
					IntPtr u = Msg(urls, S("objectAtIndex:"), (IntPtr)i);
					string p = FromStr(Msg(u, S("path")));
					bool isDir = DirAccess.DirExistsAbsolute(p);
					string detail;
					if (isDir) { using var d = DirAccess.Open(p); detail = d == null ? "dir not openable" : "dir entries=" + d.GetFiles().Length + " files, " + d.GetDirectories().Length + " dirs"; }
					else { using var f = FileAccess.Open(p, FileAccess.ModeFlags.Read); detail = f == null ? "file NOT readable err=" + FileAccess.GetOpenError() : "file readable, bytes=" + f.GetLength(); }
					Dbg($"probe url[{i}] {p} => {detail}");
				}
			}
			catch (Exception ex) { Dbg("probe failed " + ex.Message); }
			return;
		}
		try
		{
			IntPtr url = Msg(urls, S("firstObject"));
			if (url == IntPtr.Zero) return;
			byte got = MsgBool(url, S("startAccessingSecurityScopedResource"));   // needed to make the bookmark
			IntPtr data = MsgBookmark(url, S("bookmarkDataWithOptions:includingResourceValuesForKeys:relativeToURL:error:"), UIntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
			string name = FromStr(Msg(url, S("lastPathComponent")));
			if (got != 0) Msg(url, S("stopAccessingSecurityScopedResource"));
			if (data == IntPtr.Zero) { e?.BootLog("SyncFolder: no bookmark for the picked folder"); return; }
			int n = (int)(ulong)MsgLen(data, S("length"));
			byte[] b = new byte[n];
			Marshal.Copy(Msg(data, S("bytes")), b, 0, n);
			using (var f = FileAccess.Open(BookmarkPath + ".part", FileAccess.ModeFlags.Write)) f.StoreBuffer(b);
			DirAccess.RenameAbsolute(BookmarkPath + ".part", BookmarkPath);
			PickedName = name ?? "";
			e?.BootLog($"SyncFolder: picked '{name}' ({n} bytes of bookmark)");
			Wa2PcSync.Attach(e);              // sync may have been off until now
			Wa2PcSync.Request("load");
			OnPicked?.Invoke();
		}
		catch (Exception ex) { e?.BootLog("SyncFolder: pick failed: " + ex.Message); }
	}

	// ---- using the saved folder ----
	// Resolves the bookmark and starts access; returns the folder path or null. Call End() when done.
	public static string Begin()
	{
		if (!HasBookmark) return null;
		var e = Wa2EngineMain.Engine;
		try
		{
			byte[] b = FileAccess.GetFileAsBytes(BookmarkPath);
			if (b == null || b.Length == 0) return null;
			IntPtr mem = Marshal.AllocHGlobal(b.Length);
			Marshal.Copy(b, 0, mem, b.Length);
			IntPtr data = MsgBytes(objc_getClass("NSData"), S("dataWithBytes:length:"), mem, (UIntPtr)(uint)b.Length);
			Marshal.FreeHGlobal(mem);
			byte stale = 0;
			IntPtr url = MsgResolve(objc_getClass("NSURL"), S("URLByResolvingBookmarkData:options:relativeToURL:bookmarkDataIsStale:error:"), data, UIntPtr.Zero, IntPtr.Zero, ref stale, IntPtr.Zero);
			if (url == IntPtr.Zero) { e?.BootLog("SyncFolder: the saved folder cannot be found (pick it again)"); return null; }
			Msg(url, S("retain"));
			MsgBool(url, S("startAccessingSecurityScopedResource"));
			_scopedUrl = url;
			if (stale != 0)
			{
				IntPtr fresh = MsgBookmark(url, S("bookmarkDataWithOptions:includingResourceValuesForKeys:relativeToURL:error:"), UIntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
				if (fresh != IntPtr.Zero)
				{
					int n = (int)(ulong)MsgLen(fresh, S("length"));
					byte[] nb = new byte[n];
					Marshal.Copy(Msg(fresh, S("bytes")), nb, 0, n);
					using (var f = FileAccess.Open(BookmarkPath + ".part", FileAccess.ModeFlags.Write)) f.StoreBuffer(nb);
					DirAccess.RenameAbsolute(BookmarkPath + ".part", BookmarkPath);
				}
			}
			return FromStr(Msg(url, S("path")));
		}
		catch (Exception ex) { e?.BootLog("SyncFolder: cannot open the saved folder: " + ex.Message); return null; }
	}

	public static void End()
	{
		if (_scopedUrl == IntPtr.Zero) return;
		try { Msg(_scopedUrl, S("stopAccessingSecurityScopedResource")); Msg(_scopedUrl, S("release")); } catch (Exception) { }
		_scopedUrl = IntPtr.Zero;
	}

	// Ask iCloud to fetch a file that is only in the cloud (a ".name.icloud" placeholder, or a dataless file).
	public static void StartDownload(string path)
	{
		if (!Available) return;
		try
		{
			IntPtr url = Msg(objc_getClass("NSURL"), S("fileURLWithPath:"), Str(path));
			IntPtr fm = Msg(objc_getClass("NSFileManager"), S("defaultManager"));
			MsgUrlErr(fm, S("startDownloadingUbiquitousItemAtURL:error:"), url, IntPtr.Zero);
		}
		catch (Exception) { }
	}
}
