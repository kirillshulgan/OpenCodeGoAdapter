using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using OpenCodeGoAdapter.Localization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>Owned by the application, including setup and periods when Kestrel is stopped.</summary>
public sealed class ApplicationInstance : IDisposable
{
    public const int AlreadyRunning = 2;
    public const int Unavailable = 3;

    private readonly TaskCompletionSource<int> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _release = new();
    private readonly Thread? _owner;
    private int _disposed;

    public int ExitCode { get; }
    public string? Error { get; }
    public ApplicationPaths? Paths { get; }

    public ApplicationInstance(Func<ApplicationPaths> resolvePaths)
    {
        try
        {
            Paths = resolvePaths();
            var owner = new Thread(OwnDirectory) { IsBackground = true, Name = "Adapter directory mutex" };
            owner.Start();
            _owner = owner;
            ExitCode = _ready.Task.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            ExitCode = Unavailable;
        }
        if (ExitCode != 0)
            Error = DescribeFailure(Paths, ExitCode);
    }

    private void OwnDirectory()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            var directory = Directory.CreateDirectory(Paths!.DirectoryPath);
            using var handle = CreateFileW(directory.FullName, 0, FileShare.ReadWrite, IntPtr.Zero,
                FileMode.Open, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return;

            var name = GetMutexName(handle);
            if (name == null) return;
            using var mutex = new Mutex(false, name);
            try
            {
                if (!mutex.WaitOne(0))
                {
                    _ready.SetResult(AlreadyRunning);
                    return;
                }
            }
            catch (AbandonedMutexException)
            {
                // WaitOne transferred ownership. Startup validates the files on every launch.
            }

            try
            {
                _ready.SetResult(0);
                _release.Wait();
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or WaitHandleCannotBeOpenedException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        {
            // Access denied or a conflicting object type must never allow an unlocked start.
        }
        finally { _ready.TrySetResult(Unavailable); }
    }

    private static string? GetMutexName(SafeFileHandle handle)
    {
        // Resolve junctions, short names and volume aliases, including links in parent directories.
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, VolumeNameGuid);
        if (length == 0 || length >= path.Capacity) return null;
        var normalized = path.ToString().TrimEnd('\\').ToUpperInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return @"Global\OpenCodeGoAdapter-" + Convert.ToHexString(digest);
    }

    private static string DescribeFailure(ApplicationPaths? paths, int code)
    {
        var language = new LocalizationService(NullLogger<LocalizationService>.Instance);
        language.SetLanguage("ru");
        if (paths != null)
        {
            try
            {
                var shared = Path.Combine(paths.DirectoryPath, "settings.json");
                // Do not load, recover or migrate the owner's settings.
                using var file = new FileStream(File.Exists(shared) ? shared : paths.SettingsPath,
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length <= 1024 * 1024)
                {
                    using var json = JsonDocument.Parse(file, new JsonDocumentOptions
                        { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    if (json.RootElement.ValueKind == JsonValueKind.Object)
                        foreach (var field in json.RootElement.EnumerateObject())
                            if (field.Name.Equals("Language", StringComparison.OrdinalIgnoreCase) &&
                                field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == "en")
                                language.SetLanguage("en");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return language[code == AlreadyRunning ? "Instance.Busy" : "Instance.Unavailable"];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _release.Set();
        _owner?.Join();
        _release.Dispose();
    }

    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint VolumeNameGuid = 1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
        uint capacity, uint flags);
}
