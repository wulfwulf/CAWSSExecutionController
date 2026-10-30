namespace ExecutionController.Tests;

/// <summary>
/// A fact about something only Linux has, e.g. /proc or symlinks any user can create, so it is skipped on
/// other systems. CI and the production server run Linux, so it always runs there.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Needs Linux";
        }
    }
}
