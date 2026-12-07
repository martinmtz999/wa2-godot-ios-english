using Godot;

// [DEBUG-pick] temporary: logs the touches Godot receives while the folder picker is up.
public partial class Wa2PickProbe : Node
{
	public static Wa2PickProbe Inst;
	public override void _Input(InputEvent ev)
	{
		if (!Wa2FolderAccess.PickerUp) return;
		if (ev is InputEventScreenTouch t && t.Pressed) Wa2FolderAccess.Dbg($"GODOT RECEIVED touch while picker up at {t.Position}");
	}
}
