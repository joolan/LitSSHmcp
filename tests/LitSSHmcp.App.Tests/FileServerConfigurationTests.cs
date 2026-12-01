using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.Services.Backup;
using LitSSHmcp.App.Views.Tools;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.FileServer;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class FileServerConfigurationTests
{
    [Fact]
    public void Backup_catalog_includes_file_server_config()
    {
        var descriptor = Assert.Single(BackupItemCatalog.Descriptors,
            item => item.Id == "file-server-config");
        Assert.Equal("file-server.json", Path.GetFileName(
            descriptor.ResolvePath(new AppConfig(), @"C:\data")));

        var item = Assert.Single(
            BackupItemCatalog.Build(new AppConfig(), @"C:\data", new[] { "file-server-config" }));
        Assert.Equal(@"C:\data\file-server.json", item.Path);
        Assert.Equal(BackupItemKind.File, item.Descriptor.Kind);
    }

    [Fact]
    public void File_server_tool_window_parses_xaml()
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { _ = new FileServerToolWindow(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(captured);
    }

    [Fact]
    public void Firewall_commands_cover_url_acl_and_tcp_port()
    {
        var service = new FileServerFirewallService();
        var options = new FileServerOptions
        {
            BindAddress = "0.0.0.0",
            Port = 18088
        };

        var commands = service.BuildAddCommands(options);
        Assert.Contains("add urlacl", commands);
        Assert.Contains("url=http://+:18088/", commands);
        Assert.Contains("localport=18088", commands);
        Assert.Contains("profile=private", commands);

        var remove = service.BuildRemoveCommands(options);
        Assert.Contains("delete rule", remove);
        Assert.Contains("delete urlacl", remove);

        var loopback = new FileServerOptions { BindAddress = "127.0.0.1", Port = 18088 };
        Assert.False(FileServerFirewallService.RequiresElevation(loopback));
        Assert.Empty(service.BuildAddCommands(loopback));
    }

    [Fact]
    public async Task Host_service_start_if_enabled_binds_and_stops()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "litssh-file-server-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var root = Path.Combine(directory, "share");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(directory, "file-server.json");
            using var service = new FileServerHostService(path);
            var document = new FileServerDocument();
            document.Options.BindAddress = "127.0.0.1";
            document.Options.Port = FreePort();
            document.Options.RootDirectory = root;
            document.Options.TemporaryEnableMinutes = 0;

            await service.SaveAsync(document);
            Assert.False(await service.StartIfEnabledAsync());
            Assert.False(service.Status.Running);

            document.Options.Enabled = true;
            await service.SaveAsync(document);
            Assert.True(await service.StartIfEnabledAsync());
            Assert.True(service.Status.Running);

            using var client = new HttpClient { BaseAddress = new Uri(service.Status.Endpoint!) };
            var session = await client.GetStringAsync("/api/session");
            Assert.Contains("rootName", session);

            await service.StopAsync();
            Assert.False(service.Status.Running);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task Host_service_persists_document_and_rejects_invalid_config()
    {
        var directory = Path.Combine(Path.GetTempPath(),
            "litssh-file-server-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var root = Path.Combine(directory, "share");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(directory, "file-server.json");
            using var service = new FileServerHostService(path);
            var document = new FileServerDocument();
            document.Options.BindAddress = "127.0.0.1";
            document.Options.Port = 18088;
            document.Options.RootDirectory = root;
            document.Options.AllowUpload = true;
            document.Options.AllowAnonymousUpload = true;
            document.Options.AllowedClientCidrs.Add("192.168.1.0/24");

            await service.SaveAsync(document);
            Assert.True(File.Exists(path));

            var loaded = await service.LoadAsync();
            Assert.Equal(root, loaded.Options.RootDirectory);
            Assert.Equal(18088, loaded.Options.Port);
            Assert.True(loaded.Options.AllowUpload);
            Assert.True(loaded.Options.AllowAnonymousUpload);
            Assert.Equal(new[] { "192.168.1.0/24" }, loaded.Options.AllowedClientCidrs);

            var invalid = new FileServerDocument();
            invalid.Options.RootDirectory = Path.Combine(directory, "missing");
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.SaveAsync(invalid));
            Assert.False(service.Status.Running);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* ignore */ }
        }
    }
}
