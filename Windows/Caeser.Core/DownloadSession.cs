namespace Caeser.Core;

public sealed record DownloadResult(bool Succeeded, bool Cancelled, string? Error);

public sealed class DownloadSession(ToolLocator tools, IProcessRunner runner)
{
    private async Task<Uri?> FindSpotifyMatchAsync(Uri url, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"Caeser-faixa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "faixa.spotdl");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));
            var result = await runner.RunAsync(new(tools.Tool("spotdl.exe"),
                ["save", url.AbsoluteUri, "--save-file", file, "--preload", "--audio", "youtube", "youtube-music",
                 "--ffmpeg", tools.Tool("ffmpeg.exe"), "--threads", "1", "--headless", "--simple-tui",
                 "--max-retries", "1", "--log-level", "ERROR", "--lyrics"],
                folder, tools.EnvironmentVariables()), _ => { }, timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.ExitCode != 0 || !File.Exists(file) || new FileInfo(file).Length > 8_000_000) return null;
            return PreviewService.ParseSpotify(await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false), url).MatchedUrl;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException)
        { return null; }
        finally { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    public async Task<DownloadResult> RunAsync(
        DownloadRequest request, Action<string> output, CancellationToken cancellationToken)
    {
        var missing = tools.Missing(request.Source, request.Clip != null);
        if (missing.Count > 0)
            return new(false, false,
                $"Pacote incompleto: {string.Join(", ", missing)}. Extraia o pacote inteiro ou reinstale o Caeser.");
        string? temporary = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(request.Destination);
            // Probe only a uniquely named file owned by this run; never overwrite a user's file.
            var probe = Path.Combine(request.Destination, $".caeser-write-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            var progress = new DownloadProgress();
            ProcessCommand command;
            string? report = null;
            if (request.Source == DownloadSource.Spotify && request.Clip != null && request.MatchedUrl == null)
            {
                // Um trecho do Spotify é cortado na versão da faixa encontrada no YouTube.
                output("Localizando a faixa no YouTube…");
                var matched = await FindSpotifyMatchAsync(request.Url, cancellationToken).ConfigureAwait(false);
                if (matched == null) return new(false, false, "Não encontrei uma versão da faixa no YouTube.");
                request = request with { MatchedUrl = matched };
            }
            if (request.Extractor == DownloadSource.Spotify)
            {
                temporary = Path.Combine(Path.GetTempPath(), $"Caeser-{Guid.NewGuid():N}");
                Directory.CreateDirectory(temporary);
                report = Path.Combine(temporary, "errors.txt");
                command = new(tools.Tool("spotdl.exe"),
                    request.SpotifyArguments(tools.Tool("ffmpeg.exe"), report),
                    request.Destination, tools.EnvironmentVariables());
            }
            else
            {
                var arguments = request.VideoArguments(tools.ToolsDirectory).ToList();
                if (request.FileName != null)
                {
                    temporary = Path.Combine(Path.GetTempPath(), $"Caeser-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(temporary);
                    arguments.InsertRange(arguments.Count - 2, new[] { "--paths", temporary, "--paths", "temp:" + temporary });
                }
                command = new(tools.Tool("yt-dlp.exe"), arguments, request.Destination, tools.EnvironmentVariables());
            }
            var namedFiles = new List<string>();
            var savedAny = false;
            var gate = new object();
            var result = await runner.RunAsync(command, line =>
            {
                // stdout/stderr are drained concurrently. Keep completion state coherent.
                lock (gate)
                {
                    var clean = progress.Receive(line, request.Extractor);
                    if (clean.StartsWith("CAESER_FILE:", StringComparison.Ordinal)) savedAny = true;
                    if (request.FileName != null && request.Extractor == DownloadSource.Video &&
                        clean.StartsWith("CAESER_FILE:", StringComparison.Ordinal))
                    {
                        var path = System.Text.Json.JsonSerializer.Deserialize<string>(clean["CAESER_FILE:".Length..]);
                        if (path != null) namedFiles.Add(path);
                    }
                    else if (clean.Length > 0) output(clean);
                }
            }, cancellationToken).ConfigureAwait(false);
            if (result.Cancelled || cancellationToken.IsCancellationRequested) return new(false, true, null);
            string? errors = null;
            if (report != null && File.Exists(report))
            {
                using var reader = new StreamReader(report);
                var text = new char[4096];
                var length = await reader.ReadBlockAsync(text).ConfigureAwait(false);
                errors = new string(text, 0, length);
            }
            var error = progress.CompletionError(result.ExitCode, request.Extractor, errors);
            // O filtro de duração do yt-dlp pula o vídeo sem erro quando o trecho não cabe nele.
            if (error == null && request.Clip != null && !savedAny)
                return new(false, false, "O trecho não foi salvo. Confira se o início e o fim cabem na duração do vídeo.");
            if (error == null && request.FileName != null && request.Extractor == DownloadSource.Video)
            {
                if (namedFiles.Count == 0) return new(false, false, "Nenhum arquivo foi salvo. Confira o link e tente novamente.");
                foreach (var source in namedFiles)
                {
                    var destination = Path.Combine(request.Destination, Path.GetFileName(source));
                    if (!File.Exists(destination)) File.Move(source, destination);
                    output("CAESER_FILE:" + System.Text.Json.JsonSerializer.Serialize(destination));
                }
            }
            return new(error == null, false, error);
        }
        catch (OperationCanceledException) { return new(false, true, null); }
        catch (UnauthorizedAccessException)
        { return new(false, false, "Esta pasta não permite salvar arquivos. Escolha outra pasta de destino."); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or TimeoutException or System.Text.Json.JsonException)
        { return new(false, false, $"Não consegui concluir o download: {e.Message}"); }
        finally
        {
            // This exact temporary directory was created above; downloaded media is never removed.
            if (temporary != null)
                try { Directory.Delete(temporary, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
