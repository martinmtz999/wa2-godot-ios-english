using Godot;
using System.Threading.Tasks;

// VNDB list link (stub: filled in by the next commit).
public static class Wa2Vndb
{
	public static bool Linked => false;
	public static string UserName => "";
	public static string Note => "";
	public static int QueueLength => 0;
	public static void Init(Wa2EngineMain e) { }
	public static Task<string> Link(string token) => Task.FromResult("not implemented");
	public static void Unlink() { }
	public static void OnChapterStart() { }
	public static void OnChapterFinished() { }
	public static void Rate(int n) { }
	public static void SkipRating() { }
	public static Task Flush() => Task.CompletedTask;
}
