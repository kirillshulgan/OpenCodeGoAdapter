using OpenCodeGoAdapter.Configuration.Enum;
using System.ComponentModel.DataAnnotations;

namespace OpenCodeGoAdapter.Configuration;

/// <summary>Visual preferences stored independently from shared settings.</summary>
public sealed record ConsoleAppearance
{
    [EnumDataType(typeof(DisplayModeEnum))]
    public DisplayModeEnum DisplayMode { get; init; } = DisplayModeEnum.Dashboard;
    public bool UseColors { get; init; } = true;
    [Range(100, 5000)]
    public int RefreshIntervalMs { get; init; } = 500;
    [Required, RegularExpression(@"^(HH:mm:ss|HH:mm:ss\.fff|yyyy-MM-dd HH:mm:ss)$")]
    public string TimestampFormat { get; init; } = "HH:mm:ss";
}

/// <summary>Combined snapshot for the existing CLI and deserialization of 0.0.2 files.</summary>
public sealed record ConsoleSettings : SharedSettings
{
    public ConsoleSettings() { }

    public ConsoleSettings(SharedSettings shared, ConsoleAppearance appearance) : base(shared)
    {
        DisplayMode = appearance.DisplayMode;
        UseColors = appearance.UseColors;
        RefreshIntervalMs = appearance.RefreshIntervalMs;
        TimestampFormat = appearance.TimestampFormat;
    }

    public DisplayModeEnum DisplayMode { get; init; } = DisplayModeEnum.Dashboard;
    public bool UseColors { get; init; } = true;
    public int RefreshIntervalMs { get; init; } = 500;
    public string TimestampFormat { get; init; } = "HH:mm:ss";
    public ConsoleAppearance Appearance() => new()
    {
        DisplayMode = DisplayMode, UseColors = UseColors,
        RefreshIntervalMs = RefreshIntervalMs, TimestampFormat = TimestampFormat
    };

    public static ConsoleSettings CreateDefault() => new();
}
