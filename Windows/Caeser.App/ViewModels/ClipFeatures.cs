using Caeser.Core;
using Microsoft.UI.Xaml;

namespace Caeser.App.ViewModels;

/// <summary>Corte de vídeo e de áudio: início e fim opcionais, com a mesma validação da edição Linux.</summary>
public sealed partial class DownloadViewModel
{
    private bool clipEnabled;
    private string clipStart = "", clipEnd = "";

    public bool ClipEnabled
    { get => clipEnabled; set { if (clipEnabled != value) { clipEnabled = value; Error = null; Changed(); } } }
    public string ClipStart
    { get => clipStart; set { if (clipStart != value) { clipStart = value; Changed(); } } }
    public string ClipEnd
    { get => clipEnd; set { if (clipEnd != value) { clipEnd = value; Changed(); } } }

    public bool ClipAudio => Source == DownloadSource.Spotify || Format.Value == VideoFormat.Mp3;
    public string ClipHeading => ClipAudio ? "Cortar áudio" : "Cortar vídeo";
    public string ClipFormatLabel => ClipAudio ? "MP3" : "MP4";
    public string ClipHelp => Source == DownloadSource.Spotify
        ? "O trecho usa a versão da faixa encontrada no YouTube. Deixe o fim em branco para ir até o final."
        : "Use minutos e segundos, como 1:20. Deixe o fim em branco para ir até o final.";
    public string ClipToggleText => ClipEnabled ? "Desativar" : "Ativar";
    public string ClipToggleName => (ClipEnabled ? "Desativar" : "Ativar") + " corte de " + (ClipAudio ? "áudio" : "vídeo");
    public Visibility ClipVisibility => Show(ClipEnabled);
    public Visibility ClipTimelineVisibility => Show(ClipTimeline != null);

    /// <summary>Posição do trecho na duração total, de 0 a 1, quando a duração é conhecida.</summary>
    public (double Start, double End)? ClipTimeline
    {
        get
        {
            if (!ClipEnabled || Preview?.Duration is not { } duration || duration <= 0 || duration >= 31536000 ||
                !TryGetClip(out var clip, out _) || clip == null) return null;
            return (Math.Min(1, clip.Start / duration), clip.End is { } end ? Math.Min(1, end / duration) : 1);
        }
    }

    public string ClipFeedback
    {
        get
        {
            if (!ClipEnabled) return "";
            if (!TryGetClip(out var clip, out var error))
                return error == Clip.FormatError && string.IsNullOrWhiteSpace(ClipStart) ? "Use minutos e segundos, como 1:20." : error!;
            return clip!.End is { } end ? "Duração do trecho · " + Clip.Timestamp(end - clip.Start) : $"De {Clip.Timestamp(clip.Start)} até o fim.";
        }
    }

    public bool TryGetClip(out Clip? clip, out string? error)
    {
        clip = null; error = null;
        if (!ClipEnabled) return true;
        try
        {
            if (!string.IsNullOrWhiteSpace(text)) Clip.ValidateInput(text, source);
            clip = Clip.Parse(clipStart, clipEnd, Preview?.Duration);
            return true;
        }
        catch (ArgumentException e) { error = e.Message; return false; }
    }
}
