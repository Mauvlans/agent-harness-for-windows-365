using System.Diagnostics;
using System.Globalization;
using System.Text;
namespace AgentHarness.Frontend;

internal static class RecordingAssembler
{
    // Shell-free arguments, controlled relative filenames, bounded subprocess and no provider output logging.
    internal static async Task RunAsync(string directory, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo("ffmpeg") { WorkingDirectory = directory, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("recording_encoder_unavailable");
        var stderr = process.StandardError.ReadToEndAsync(ct); var stdout = process.StandardOutput.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); await Task.WhenAll(stderr, stdout); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        if (process.ExitCode != 0) throw new IOException("recording_encoder_failed");
    }
    internal static async Task AssembleAsync(string directory, RecordingManifest row, CancellationToken ct, bool publish = true)
    {
        SessionRecordingStore.SafePath(directory);
        // Black intervals represent pauses/missing frames, not a frozen desktop falsely shown as captured.
        await RunAsync(directory, ["-f", "lavfi", "-i", "color=c=black:s=1280x720", "-frames:v", "1", "-threads", "1", "gap.png"], ct);
        SessionRecordingStore.Protect(Path.Combine(directory, "gap.png"));
        var end = row.UpdatedAt > row.StartedAt.AddSeconds(1) ? row.UpdatedAt : row.StartedAt.AddSeconds(1);
        var cuts = row.Frames.Select(f => (f.At, File: f.File)).Concat(row.Events.Where(e => e.Kind is "recording_off" or "recording_on" or "recording_gap").Select(e => (e.At, File: "gap.png")))
            .Append((At: row.StartedAt, File: "gap.png")).Where(c => c.At >= row.StartedAt && c.At < end).OrderBy(c => c.At).ThenBy(c => c.File == "gap.png" ? 0 : 1).ToArray();
        var concat = new StringBuilder();
        for (var i = 0; i < cuts.Length; i++)
        {
            var duration = ((i + 1 < cuts.Length ? cuts[i + 1].At : end) - cuts[i].At).TotalSeconds;
            if (duration <= 0) continue;
            SessionRecordingStore.SafePath(Path.Combine(directory, cuts[i].File));
            concat.AppendLine($"file '{cuts[i].File}'").AppendLine("duration " + duration.ToString("0.000", CultureInfo.InvariantCulture));
        }
        concat.AppendLine($"file '{cuts.LastOrDefault().File ?? "gap.png"}'");
        SessionRecordingStore.Write(Path.Combine(directory, "frames.txt"), Encoding.UTF8.GetBytes(concat.ToString()));
        var captions = new StringBuilder();
        var captionCuts = row.Events.Select(e => e.At).Concat(row.Frames.Select(f => f.At)).Append(row.StartedAt).Distinct().Where(t => t >= row.StartedAt && t < end).Order().ToArray();
        string Time(DateTimeOffset at) => (at - row.StartedAt).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);
        for (var i = 0; i < captionCuts.Length; i++)
        {
            var at = captionCuts[i]; var next = i + 1 < captionCuts.Length ? captionCuts[i + 1] : end;
            var caption = row.Events.Where(e => e.At <= at).MaxBy(e => e.At)?.Caption ?? "No screenshot available";
            // Captions originate exclusively from ActivityProjection; strip subtitle control characters too.
            caption = caption.Replace("\r", " ").Replace("\n", " ").Replace("{", "").Replace("}", "");
            captions.AppendLine((i + 1).ToString(CultureInfo.InvariantCulture)).AppendLine($"{Time(at)} --> {Time(next)}")
                .AppendLine($"{at:yyyy-MM-dd HH:mm:ss} UTC - {caption}").AppendLine();
        }
        SessionRecordingStore.Write(Path.Combine(directory, "captions.srt"), Encoding.UTF8.GetBytes(captions.ToString()));
        var filter = "fps=1,scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,subtitles=captions.srt:force_style='FontName=DejaVu Sans,FontSize=18,Alignment=2,Outline=2'";
        await RunAsync(directory, ["-f", "concat", "-safe", "1", "-i", "frames.txt", "-vf", filter, "-r", "1", "-t", (end - row.StartedAt).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture), "-c:v", "libx264", "-threads", "2", "-preset", "medium", "-crf", "30", "-maxrate", "500k", "-bufsize", "1000k", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4", "recording.new.mp4"], ct);
        var temp = Path.Combine(directory, "recording.new.mp4"); SessionRecordingStore.Protect(temp);
        var header = new byte[8]; using (var stream = File.OpenRead(temp)) { if (stream.Read(header) != 8 || !header.AsSpan(4, 4).SequenceEqual("ftyp"u8)) throw new IOException("recording_encoder_invalid"); }
        if (publish) File.Move(temp, Path.Combine(directory, "recording.mp4"), true);
    }
}
