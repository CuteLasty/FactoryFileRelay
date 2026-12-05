using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class WindowsOverwriteTheoryAttribute : TheoryAttribute
{
    public WindowsOverwriteTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).DriveFormat != "NTFS")
            Skip = "Windows NTFS is required for overwrite validation.";
    }
}
