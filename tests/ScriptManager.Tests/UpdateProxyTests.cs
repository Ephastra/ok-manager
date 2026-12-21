using System.Net;
using System.Net.Sockets;
using System.Text;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

[CollectionDefinition("Update proxy", DisableParallelization = true)]
public sealed class UpdateProxyCollection { }

[Collection("Update proxy")]
public sealed class UpdateProxyTests
{
    [Fact]
    public async Task GitOverrideIsLimitedToTheUpdateCommand()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var before = await GitCli.RunAsync(dir.FullName, ["config", "--get", "http.proxy"]);
            UpdateProxy.Shared.Configure(UpdateProxy.Parse("127.0.0.1:54321"));
            var effective = await GitCli.CheckedAsync(dir.FullName, ["config", "--get", "http.proxy"]);
            Assert.Equal("http://127.0.0.1:54321", effective.Trim());
            UpdateProxy.Shared.Configure(null);
            Assert.Equal(before, await GitCli.RunAsync(dir.FullName, ["config", "--get", "http.proxy"]));
        }
        finally
        {
            UpdateProxy.Shared.Configure(null);
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task UpdateChildrenGetProxyWithoutChangingNormalLaunches()
    {
        var proxy = new UpdateProxy();
        var normal = new Dictionary<string, string> { ["PYAPPIFY_PACKAGE_DIR"] = "fixture" };
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        async Task<string> ReadChild(Dictionary<string, string> env)
        {
            var result = await ProcessRunner.RunAsync(cmd,
                ["/d", "/c", "set HTTPS_PROXY & set PYAPPIFY_PACKAGE_DIR & set PYTHONNOUSERSITE & exit /b 0"],
                Environment.SystemDirectory, environment: env);
            Assert.Equal(0, result.ExitCode);
            return string.Join(",", result.StdOut.Split(Environment.NewLine).Where(line =>
                line.EndsWith("=http://127.0.0.1:54321") || line.EndsWith("=fixture") || line.EndsWith("=1")));
        }

        var baseline = await ReadChild(normal);
        proxy.Configure(UpdateProxy.Parse("127.0.0.1:54321"));
        Assert.Contains("=http://127.0.0.1:54321,PYAPPIFY_PACKAGE_DIR=fixture", await ReadChild(proxy.EnvironmentForUpdate(normal)));
        var pip = proxy.PipEnvironment();
        Assert.Empty(pip["PYTHONPATH"]);
        Assert.Empty(pip["VIRTUAL_ENV"]);
        Assert.EndsWith("PYTHONNOUSERSITE=1", await ReadChild(pip));
        Assert.Equal("http://127.0.0.1:54321", pip["HTTP_PROXY"]);
        Assert.Equal(baseline, await ReadChild(normal));
        Assert.Single(normal);
        proxy.Configure(null);
        Assert.Equal(baseline, await ReadChild(proxy.EnvironmentForUpdate(normal)));
        Assert.False(proxy.PipEnvironment().ContainsKey("HTTPS_PROXY"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://host:70000")]
    [InlineData("http://name:pass@host")]
    [InlineData("https://host/path")]
    [InlineData("file:///C:/proxy")]
    [InlineData("127.0.0.1:0")]
    public void InvalidAddressesRejected(string value) => Assert.Null(UpdateProxy.Parse(value));

    [Fact]
    public async Task AddressAndSwitchPersist()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new StateStoreService(new AppPaths(dir.FullName));
            var state = store.Load();
            Assert.False(state.UpdateProxyEnabled);
            Assert.Equal("http://127.0.0.1:7897", state.UpdateProxyAddress);
            state.UpdateProxyEnabled = true;
            state.UpdateProxyAddress = "127.0.0.1:8090";
            await store.SaveAsync(state);
            var copy = new AppState();
            copy.CopyFrom(store.Load());
            Assert.True(copy.UpdateProxyEnabled);
            Assert.Equal("127.0.0.1:8090", copy.UpdateProxyAddress);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ExistingClientRoutesToChangedProxyAndScopesHelperVariables()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var proxy = new UpdateProxy();
        using var client = new HttpClient(proxy.CreateHandler());
        foreach (var round in new[] { 1, 2 })
        {
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var endpoint = server.LocalEndpoint.ToString()!;
            proxy.Configure(UpdateProxy.Parse(endpoint));
            Assert.True(proxy.IsBypassed(new Uri("http://127.0.0.1/")));
            Assert.True(proxy.IsBypassed(new Uri("http://[::1]/")));
            var env = proxy.EnvironmentForUpdate(new() { ["PYTHONHOME"] = "" });
            Assert.Equal("http://" + endpoint, env["HTTPS_PROXY"]);
            Assert.Equal(env["HTTPS_PROXY"], env["HTTP_PROXY"]);
            Assert.True(env.ContainsKey("PYTHONHOME"));
            var request = client.GetStringAsync("http://example.invalid/releases", cts.Token);
            using var connection = await server.AcceptTcpClientAsync(cts.Token);
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            Assert.StartsWith("GET http://example.invalid/releases ", await reader.ReadLineAsync(cts.Token));
            while (await reader.ReadLineAsync(cts.Token) is { Length: > 0 }) { }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: 1\r\nConnection: close\r\n\r\n{round}"), cts.Token);
            Assert.Equal(round.ToString(), await request);
        }
        proxy.Configure(null);
        Assert.Empty(proxy.EnvironmentForUpdate());
        var destination = new Uri("http://example.invalid/releases");
        Assert.Equal(HttpClient.DefaultProxy.IsBypassed(destination), proxy.IsBypassed(destination));
        Assert.Equal(HttpClient.DefaultProxy.GetProxy(destination), proxy.GetProxy(destination));
    }
}
