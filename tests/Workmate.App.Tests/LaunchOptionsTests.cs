using Xunit;

namespace Workmate;

public sealed class LaunchOptionsTests
{
    [Fact]
    public void NoArgumentsUsesLauncherSettingAndDefaultPort()
    {
        var options = LaunchOptions.Parse(Array.Empty<string>());
        Assert.Null(options.DataRoot);
        Assert.Equal(LaunchOptions.DefaultPort, options.Port);
    }

    [Fact]
    public void DataRootAndPortCanBeGivenAsSeparateArguments()
    {
        var options = LaunchOptions.Parse(["--data-root", @"D:\workmate-Test", "--port", "9393"]);
        Assert.Equal(Path.GetFullPath(@"D:\workmate-Test"), options.DataRoot);
        Assert.Equal(9393, options.Port);
    }

    [Fact]
    public void DataRootAndPortCanBeGivenWithEqualsSign()
    {
        var options = LaunchOptions.Parse([@"--data-root=D:\workmate-Test", "--port=9394"]);
        Assert.Equal(Path.GetFullPath(@"D:\workmate-Test"), options.DataRoot);
        Assert.Equal(9394, options.Port);
    }

    [Fact]
    public void OutOfRangePortFallsBackToTheDefault()
    {
        Assert.Equal(LaunchOptions.DefaultPort, LaunchOptions.Parse(["--port", "0"]).Port);
        Assert.Equal(LaunchOptions.DefaultPort, LaunchOptions.Parse(["--port", "70000"]).Port);
        Assert.Equal(LaunchOptions.DefaultPort, LaunchOptions.Parse(["--port", "abc"]).Port);
    }

    [Fact]
    public void UnknownArgumentsAreIgnored()
    {
        var options = LaunchOptions.Parse(["--verbose", "value"]);
        Assert.Null(options.DataRoot);
        Assert.Equal(LaunchOptions.DefaultPort, options.Port);
    }

    [Fact]
    public void DifferentDataRootsGetDifferentInstanceScopes()
    {
        Assert.Equal(string.Empty, LocalEndpoints.InstanceSuffix(null));
        Assert.Equal(string.Empty, LocalEndpoints.InstanceSuffix("   "));

        var first = LocalEndpoints.InstanceSuffix(@"D:\workmate-Test");
        var same = LocalEndpoints.InstanceSuffix(@"D:\workmate-Test\");
        var other = LocalEndpoints.InstanceSuffix(@"D:\workmate-Other");

        Assert.Equal(first, same);
        Assert.NotEqual(first, other);
        Assert.StartsWith(".", first);
        Assert.Equal(17, first.Length); // "." + 16 个十六进制字符
    }

    [Fact]
    public void LocalEndpointUrlFollowsTheConfiguredPort()
    {
        var original = LocalEndpoints.Port;
        try
        {
            LocalEndpoints.Port = 9393;
            Assert.Equal("127.0.0.1:9393", LocalEndpoints.Authority);
            Assert.Equal("http://127.0.0.1:9393", LocalEndpoints.BaseUrl);
        }
        finally
        {
            LocalEndpoints.Port = original;
        }
    }
}
