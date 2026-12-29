using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using OpenCodeGoAdapter.Configuration;

namespace Adapter.Desktop;

/// <summary>One opt-in shortcut in the current user's Startup folder. Never replay process arguments.</summary>
public sealed class DesktopStartup
{
    internal enum State { Off, On, Conflict, Unavailable }
    internal const string Switch = "--autostart";
    internal const string FileName = "OpenCode Go Adapter.lnk";
    private readonly string _folder;
    private readonly string _executable;
    private readonly string _arguments;

    internal DesktopStartup(string folder, string executable, ApplicationPaths paths)
    {
        _folder = folder;
        _executable = executable;
        var directory = Path.TrimEndingDirectorySeparator(paths.DirectoryPath);
        // Windows consumes backslashes immediately before a closing quote in pairs (including drive roots).
        if (directory.EndsWith('\\')) directory += '\\';
        _arguments = $"{Switch} --data-directory \"{directory}\"";
    }

    internal static DesktopStartup ForCurrentUser(ApplicationPaths paths) => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify),
        Environment.ProcessPath ?? "", paths);

    internal State Read()
    {
        if (!Path.IsPathFullyQualified(_folder) || !Path.IsPathFullyQualified(_executable) ||
            !File.Exists(_executable) || Path.GetFileName(_executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return State.Unavailable;
        var file = Path.Combine(_folder, FileName);
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return State.Conflict;
            return Matches(file) ? State.On : State.Conflict;
        }
        catch (FileNotFoundException) { return State.Off; }
        catch (DirectoryNotFoundException) { return State.Off; }
        catch (Exception ex) when (IsFailure(ex)) { return State.Unavailable; }
    }

    internal State SetEnabled(bool enabled)
    {
        var before = Read();
        if (before != (enabled ? State.Off : State.On)) return before;
        var file = Path.Combine(_folder, FileName);
        try
        {
            if (enabled)
            {
                Directory.CreateDirectory(_folder);
                var temporary = Path.Combine(_folder, $"{Guid.NewGuid():N}.tmp");
                try
                {
                    WithLink(link =>
                    {
                        link.SetPath(_executable);
                        link.SetArguments(_arguments);
                        link.SetWorkingDirectory(Path.GetDirectoryName(_executable)!);
                        ((IPersistFile)link).Save(temporary, true);
                    });
                    if (!Matches(temporary)) return State.Unavailable;
                    File.Move(temporary, file); // Never overwrite an existing user shortcut.
                }
                finally { File.Delete(temporary); }
            }
            else File.Delete(file);
            return Read();
        }
        catch (Exception ex) when (IsFailure(ex)) { return Read(); }
    }

    private static bool IsFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        COMException or InvalidCastException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private bool Matches(string file)
    {
        var (target, arguments, working) = ReadShortcut(file);
        return target.Equals(_executable, StringComparison.OrdinalIgnoreCase) &&
            working.Equals(Path.GetDirectoryName(_executable), StringComparison.OrdinalIgnoreCase) &&
            arguments.Equals(_arguments, StringComparison.OrdinalIgnoreCase);
    }

    internal static (string Target, string Arguments, string WorkingDirectory) ReadShortcut(string file)
    {
        var target = new StringBuilder(32768);
        var arguments = new StringBuilder(32768);
        var working = new StringBuilder(32768);
        WithLink(link =>
        {
            ((IPersistFile)link).Load(file, 0);
            link.GetPath(target, target.Capacity, 0, 0);
            link.GetArguments(arguments, arguments.Capacity);
            link.GetWorkingDirectory(working, working.Capacity);
        });
        return (target.ToString(), arguments.ToString(), working.ToString());
    }

    private static void WithLink(Action<IShellLink> action)
    {
        var link = (IShellLink)new ShellLink();
        try { action(link); }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    // IShellLinkW vtable. Loading a link never resolves or launches its target.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
