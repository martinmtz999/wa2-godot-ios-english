using System.Runtime.Serialization.Formatters;
using Godot;
public partial class Wa2SeAudio : Wa2Audio
{
  public int Id = -1;
  public void StopSound(float time)
  {
    Loop = false;
    Id = -1;
    StopStream(time);

  }
  public void PlaySound(int id, bool loop, float time, int volume)
  {


    Loop = loop;
    if (id != Id)
    {
      Id = id;
      Seek(0);
      SetVolume(0, 0);
      Stream = Wa2Resource.GetSeStream(id);
    }
    ApplyLoopFlag(loop);
    SetVolume(volume, time);
    Play();
  }
  // Load without playing; the next PlaySound with the same id starts it.
  public void Prepare(int id, bool loop)
  {
    Stop();
    Loop = loop;
    Id = id;
    SetVolume(0, 0);
    Stream = Wa2Resource.GetSeStream(id);
    ApplyLoopFlag(loop);
  }
  // Some SE WAVs carry their own loop points ("smpl" chunk), and Godot's loader turns them on.
  // The script's loop flag must win: a one-shot play of such a file (e.g. se_8474 snow footsteps,
  // scene 2501) otherwise repeats forever, never fires Finished, and outlives the scene.
  private void ApplyLoopFlag(bool loop)
  {
    if (!loop && Stream is AudioStreamWav wav && wav.LoopMode != AudioStreamWav.LoopModeEnum.Disabled)
    {
      wav.LoopMode = AudioStreamWav.LoopModeEnum.Disabled;
    }
  }
  public override void _Ready()
  {
    Finished += _OnFinished;

  }
  private void _OnFinished()
  {
    if (Loop)
    {
      Seek(0);
      PlaySound(Id, Loop, 0, Volume);
    }
    else
    {
      StopSound(0);
    }
  }
}