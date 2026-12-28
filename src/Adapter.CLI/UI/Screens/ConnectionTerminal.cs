using System.Diagnostics;
using System.Text;

namespace OpenCodeGoAdapter.UI.Screens;

// Deliberately keep key input out of the logger, render cache and command line.
public class ConnectionTerminal
{
    public virtual void Show(string page)
    {
        Console.Clear();
        Console.WriteLine(page);
    }

    public virtual async ValueTask<ConsoleKeyInfo> ReadAsync(CancellationToken token)
    {
        while (!Console.KeyAvailable)
            await Task.Delay(35, token);
        token.ThrowIfCancellationRequested();
        return Console.ReadKey(intercept: true);
    }

    public virtual async Task CopyLocalKeyAsync(string key, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "clip.exe"))
        {
            UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true,
            StandardInputEncoding = Encoding.ASCII
        };
        // Profile keys may use custom environment variable names.
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var process = Process.Start(info) ?? throw new IOException();
        await process.StandardInput.WriteAsync(key.AsMemory(), token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new IOException();
    }

    public virtual void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
