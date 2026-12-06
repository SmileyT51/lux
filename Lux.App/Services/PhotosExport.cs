using System.Diagnostics;
using Lux.Library;

namespace Lux.App.Services;

/// <summary>"Save to Photos" (macOS): exports one capture as a JPG into a temporary folder and hands it to the Photos app.</summary>
public static class PhotosExport
{
    /// <summary>Runs the export job and returns the files it wrote. Throws <see cref="IOException"/> with a plain reason when the job fails.</summary>
    public static async Task<IReadOnlyList<string>> ExportAsync(ILibrary lib, string captureId, ExportOptions options, TimeSpan timeout)
    {
        var ids = lib.Export(new[] { captureId }, options);
        var tcs = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? _, JobChangedEventArgs e)
        {
            if (!ids.Contains(e.Job.Id) || !e.Job.IsFinished) return;
            if (e.Job.State == JobState.Done) tcs.TrySetResult(e.Job.ResultFiles);
            else tcs.TrySetException(new IOException("The export did not finish" + (string.IsNullOrWhiteSpace(e.Job.Error) ? "." : ": " + e.Job.Error)));
        }
        lib.Jobs.JobChanged += Handler;
        try
        {
            // a job that finished before the handler was set
            foreach (var j in lib.Jobs.GetJobs()) if (ids.Contains(j.Id) && j.State == JobState.Done) tcs.TrySetResult(j.ResultFiles);
            return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException) { throw new IOException("The export takes too long. Look at the Queue."); }
        finally { lib.Jobs.JobChanged -= Handler; }
    }

    /// <summary>Imports the files into the Photos library (the first time macOS asks to let Lux control Photos).</summary>
    public static async Task ImportAsync(IReadOnlyList<string> files)
    {
        if (files.Count == 0) throw new IOException("There is no picture to save.");
        var psi = new ProcessStartInfo("/usr/bin/osascript") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-e", "on run argv", "-e", "set l to {}", "-e", "repeat with f in argv", "-e", "set end of l to POSIX file f", "-e", "end repeat",
                                  "-e", "tell application \"Photos\" to import l", "-e", "end run" }) psi.ArgumentList.Add(a);
        foreach (var f in files) psi.ArgumentList.Add(f);
        using var p = Process.Start(psi) ?? throw new IOException("Photos could not be started.");
        var err = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch (InvalidOperationException) { } throw new IOException("Photos did not answer."); }
        if (p.ExitCode != 0)
        {
            string text = await err.ConfigureAwait(false);
            throw new IOException(text.Contains("-1743", StringComparison.Ordinal)
                ? "Lux may not control Photos yet. Open System Settings, Privacy & Security, Automation, and allow Lux to control Photos."
                : "Photos did not take the picture: " + text.Trim());
        }
    }
}
