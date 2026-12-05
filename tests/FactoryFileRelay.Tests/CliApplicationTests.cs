using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class CliApplicationTests
{
    [Fact]
    public void Run_StartsAndExitsSuccessfully()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CliApplication.Run([], output, error);

        Assert.Equal(0, exitCode);
        Assert.Equal($"FactoryFileRelay{Environment.NewLine}", output.ToString());
        Assert.Equal(string.Empty, error.ToString());
    }
}
