using System.Text.Json;
using Xunit;

namespace Caeser.Core.Tests;

public sealed class ClipTests
{
    private const string Track = "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT";

    [Theory]
    [InlineData("1:20", "1:50", 80, 110)]
    [InlineData("0:05", "1:02:03", 5, 3723)]
    public void ParsesMinutesAndHours(string start, string end, int from, int to)
    {
        var clip = Clip.Parse(start, end);
        Assert.Equal(from, clip.Start);
        Assert.Equal(to, clip.End);
    }

    [Theory]
    [InlineData("", "1:50")]
    [InlineData("80", "1:50")]
    [InlineData("1:60", "2:00")]
    [InlineData("1:20", "1:20")]
    [InlineData("1:50", "1:20")]
    [InlineData("-1:20", "2:00")]
    public void RejectsInvalidRanges(string start, string end) =>
        Assert.Throws<ArgumentException>(() => Clip.Parse(start, end));

    [Fact]
    public void RangeMustFitTheKnownDuration()
    {
        Assert.Equal(110, Clip.Parse("1:20", "1:50", 109.4).End);
        Assert.Throws<ArgumentException>(() => Clip.Parse("1:20", "1:52", 110));
        Assert.Throws<ArgumentException>(() => Clip.Parse("1:50", "", 110));
    }

    [Fact]
    public void OpenEndedClipGoesToTheEndOfTheMedia()
    {
        var clip = Clip.Parse("1:20", " ", 110);
        Assert.Null(clip.End);
        Assert.Equal("1:20 até o fim", clip.Title);
        Assert.Equal("*80-inf", clip.Section);
        Assert.Equal(clip, JsonSerializer.Deserialize<Clip>(JsonSerializer.Serialize(clip)));
    }

    [Fact]
    public void VideoClipUsesSectionsKeyframesAndTheMp4Selector()
    {
        var request = new DownloadRequest(new("https://www.youtube.com/watch?v=example"), "C:\\Downloads", DownloadSource.Video,
            VideoQuality.P720, VideoFormat.Mp4, Clip: Clip.Parse("1:20", "1:50"));
        var args = request.VideoArguments("C:\\Tools").ToList();
        Assert.Equal("*80-110", args[args.IndexOf("--download-sections") + 1]);
        Assert.Contains("--force-keyframes-at-cuts", args);
        Assert.Equal("!is_live & duration >? 109", args[args.IndexOf("--match-filters") + 1]);
        Assert.Equal("bv[height<=720][ext=mp4]+ba[ext=m4a]/b[height<=720][ext=mp4]", args[args.IndexOf("-f") + 1]);
        Assert.Equal("%(title)s [80-110s].%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.Contains("ffmpeg_o:-c:v libx264 -preset veryfast -crf 18 -c:a aac", args);
        Assert.Equal("--", args[^2]);
    }

    [Fact]
    public void AudioClipEncodesMp3AtTheCutAndKeepsAUniqueName()
    {
        var clip = Clip.Parse("1:20", "");
        var request = new DownloadRequest(new("https://youtu.be/abc"), "C:\\Downloads", DownloadSource.Video,
            Format: VideoFormat.Mp3, Clip: clip);
        var args = request.VideoArguments("C:\\Tools").ToList();
        Assert.Equal("*80-inf", args[args.IndexOf("--download-sections") + 1]);
        Assert.Equal("!is_live & duration >? 80", args[args.IndexOf("--match-filters") + 1]);
        Assert.Equal("%(title)s [80s até o fim áudio].%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.Contains("ffmpeg_o:-vn -c:a libmp3lame -q:a 0 -f mp3", args);
        // O mesmo vídeo com trechos diferentes continua sendo downloads diferentes.
        Assert.NotEqual(DesktopLibrary.Key(request), DesktopLibrary.Key(request with { Clip = Clip.Parse("1:50", "2:00") }));
        Assert.NotEqual(DesktopLibrary.Key(request), DesktopLibrary.Key(request with { Clip = null }));
        // Convive com nomes personalizados e com a fila salva por versões anteriores.
        var named = (request with { FileName = "Meu corte" }).VideoArguments("C:\\Tools").ToList();
        Assert.Equal("Meu corte.%(ext)s", named[named.IndexOf("-o") + 1]);
        Assert.Equal(clip, JsonSerializer.Deserialize<DownloadRequest>(JsonSerializer.Serialize(request))!.Clip);
        var legacy = new DownloadRequest(request.Url, request.Destination, DownloadSource.Video);
        Assert.Null(JsonSerializer.Deserialize<DownloadRequest>(JsonSerializer.Serialize(legacy with { Clip = null }))!.Clip);
    }

    [Fact]
    public void BatchValidatesWhatCanBeCut()
    {
        var clip = Clip.Parse("1:20", "1:50");
        var video = DesktopLibrary.Batch("https://www.youtube.com/watch?v=example", DownloadSource.Video, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Automatic, null, null, clip);
        Assert.Equal(VideoFormat.Mp4, video[0].Format);
        var audio = DesktopLibrary.Batch("https://www.youtube.com/watch?v=example", DownloadSource.Video, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Mp3, null, null, clip);
        Assert.Equal(VideoFormat.Mp3, audio[0].Format);
        var spotify = DesktopLibrary.Batch(Track, DownloadSource.Spotify, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Mp3, null, null, clip)[0];
        Assert.Equal(DownloadSource.Spotify, spotify.Source);
        Assert.Equal(DownloadSource.Video, spotify.Extractor);
        Assert.Throws<ArgumentException>(() => DesktopLibrary.Batch(
            "https://www.youtube.com/watch?v=a https://www.youtube.com/watch?v=b", DownloadSource.Video, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Mp4, null, null, clip));
        Assert.Throws<ArgumentException>(() => DesktopLibrary.Batch(
            "https://www.youtube.com/playlist?list=PL1", DownloadSource.Video, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Mp4, null, null, clip));
        Assert.Throws<ArgumentException>(() => DesktopLibrary.Batch(
            "https://open.spotify.com/album/4cOdK2wGLETKBW3PvgPWqT", DownloadSource.Spotify, "C:\\Downloads",
            VideoQuality.Best, VideoFormat.Mp3, null, null, clip));
    }

    [Fact]
    public async Task SpotifyClipIsCutFromTheTrackFoundOnYouTube()
    {
        using var directory = new TemporaryDirectory();
        var tools = PrepareTools(directory.Path);
        var commands = new List<ProcessCommand>();
        var saved = Path.Combine(directory.Path, "Corte.mp3");
        var runner = new FakeRunner((command, output) =>
        {
            commands.Add(command);
            if (command.Executable.EndsWith("spotdl.exe"))
            {
                var args = command.Arguments.ToList();
                File.WriteAllText(args[args.IndexOf("--save-file") + 1], "[{\"download_url\": \"https://youtu.be/example\", \"name\": \"Faixa\"}]");
            }
            else output("CAESER_FILE:" + JsonSerializer.Serialize(saved));
            return new(0, false);
        });
        var request = new DownloadRequest(new(Track), directory.Path, DownloadSource.Spotify,
            Format: VideoFormat.Mp3, Clip: Clip.Parse("1:20", "1:50"));
        var result = await new DownloadSession(tools, runner).RunAsync(request, _ => { }, CancellationToken.None);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, commands.Count);
        Assert.EndsWith("yt-dlp.exe", commands[1].Executable);
        Assert.Equal("https://youtu.be/example", commands[1].Arguments[^1]);
        Assert.Contains("*80-110", commands[1].Arguments);
    }

    [Fact]
    public async Task ASkippedClipIsAnErrorInsteadOfSilentSuccess()
    {
        using var directory = new TemporaryDirectory();
        var tools = PrepareTools(directory.Path);
        var request = new DownloadRequest(new("https://www.youtube.com/watch?v=example"), directory.Path, DownloadSource.Video,
            Format: VideoFormat.Mp4, Clip: Clip.Parse("1:20", "1:50"));
        var result = await new DownloadSession(tools, new FakeRunner((_, _) => new(0, false)))
            .RunAsync(request, _ => { }, CancellationToken.None);
        Assert.False(result.Succeeded);
        Assert.Contains("trecho", result.Error);
    }

    private static ToolLocator PrepareTools(string directory)
    {
        var tools = new ToolLocator(directory);
        Directory.CreateDirectory(tools.ToolsDirectory);
        foreach (var name in ToolLocator.RequiredNames) File.WriteAllText(tools.Tool(name), "fixture");
        return tools;
    }

    private sealed class FakeRunner(Func<ProcessCommand, Action<string>, ProcessResult> run) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessCommand command, Action<string> output, CancellationToken cancellationToken) =>
            Task.FromResult(run(command, output));
    }
}
