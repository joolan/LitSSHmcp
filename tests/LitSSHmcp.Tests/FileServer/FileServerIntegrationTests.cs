using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LitSSHmcp.Core.Services.FileServer;
using Xunit;

namespace LitSSHmcp.Tests.FileServer;

public class FileServerIntegrationTests
{
    [Fact]
    public async Task Serves_index_and_lists_root()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var index = await client.GetStringAsync("/");
        Assert.Contains("LitSSH", index);
        Assert.Contains("/assets/app.js", index);

        var session = await ReadJsonAsync(await client.GetAsync("/api/session"));
        Assert.True(session.RootElement.GetProperty("passwordRequired").GetBoolean());
        Assert.True(session.RootElement.GetProperty("allowUpload").GetBoolean());
        Assert.False(session.RootElement.GetProperty("canUpload").GetBoolean());

        var list = await ReadJsonAsync(await client.GetAsync("/api/list?path="));
        var names = list.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry => entry.GetProperty("name").GetString()).ToArray();
        Assert.Contains("hello.txt", names);
        Assert.Contains("sub", names);
    }

    [Fact]
    public async Task Downloads_file_and_supports_range()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var full = await client.GetAsync("/api/download?path=hello.txt");
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal("hello world", await full.Content.ReadAsStringAsync());
        Assert.Equal("bytes", full.Headers.AcceptRanges.Single());

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/download?path=hello.txt");
        request.Headers.Range = new RangeHeaderValue(0, 4);
        var partial = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("hello", await partial.Content.ReadAsStringAsync());
        Assert.Contains("bytes 0-4/11", partial.Content.Headers.ContentRange?.ToString());
    }

    [Fact]
    public async Task Escape_paths_return_not_found()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/api/download?path=..%2Fsecret.txt");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Temp_directory_is_not_browsable_or_downloadable()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var tempDir = Path.Combine(fixture.Root, FileServerZip.TempDirectoryName);
        Directory.CreateDirectory(tempDir);
        await File.WriteAllTextAsync(Path.Combine(tempDir, "secret.part"), "partial");

        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/api/list?path=.litssh-tmp")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/api/download?path=.litssh-tmp%2Fsecret.part")).StatusCode);

        var zip = await client.GetAsync("/api/zip?path=");
        Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
        await using var stream = await zip.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.DoesNotContain(archive.Entries, entry =>
            entry.FullName.Contains(FileServerZip.TempDirectoryName,
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Upload_requires_login_then_accepts_csrf()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var anonymous = await client.PutAsync("/api/upload?path=up%2Fnew.txt",
            new ByteArrayContent(Encoding.UTF8.GetBytes("blocked")));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var login = await PostJsonAsync(client, "/api/login",
            new { password = Fixture.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginJson = await ReadJsonAsync(login);
        var csrf = loginJson.RootElement.GetProperty("csrfToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(csrf));

        var withoutCsrf = await client.PutAsync("/api/upload?path=up%2Fnew.txt",
            new ByteArrayContent(Encoding.UTF8.GetBytes("nope")));
        Assert.Equal(HttpStatusCode.Forbidden, withoutCsrf.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/upload?path=up%2Fnew.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("uploaded content"))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var upload = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);

        var saved = Path.Combine(fixture.Root, "up", "new.txt");
        Assert.True(File.Exists(saved));
        Assert.Equal("uploaded content", await File.ReadAllTextAsync(saved));
    }

    [Fact]
    public async Task Upload_auto_renames_same_name()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var login = await PostJsonAsync(client, "/api/login",
            new { password = Fixture.Password });
        using var loginJson = await ReadJsonAsync(login);
        var csrf = loginJson.RootElement.GetProperty("csrfToken").GetString()!;

        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/upload?path=hello.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("second"))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var upload = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        using var uploadJson = await ReadJsonAsync(upload);
        Assert.True(uploadJson.RootElement.GetProperty("renamed").GetBoolean());
        Assert.True(File.Exists(Path.Combine(fixture.Root, "hello (1).txt")));
    }

    [Fact]
    public async Task Upload_does_not_overwrite_when_option_disabled()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var login = await PostJsonAsync(client, "/api/login",
            new { password = Fixture.Password });
        using var loginJson = await ReadJsonAsync(login);
        var csrf = loginJson.RootElement.GetProperty("csrfToken").GetString()!;

        using var request = new HttpRequestMessage(HttpMethod.Put,
            "/api/upload?path=hello.txt&overwrite=1")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("attack"))
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        var upload = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        using var uploadJson = await ReadJsonAsync(upload);
        Assert.True(uploadJson.RootElement.GetProperty("renamed").GetBoolean());
        Assert.Equal("hello world", await File.ReadAllTextAsync(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("attack", await File.ReadAllTextAsync(
            Path.Combine(fixture.Root, "hello (1).txt")));
    }

    [Fact]
    public async Task Anonymous_upload_works_when_enabled()
    {
        await using var fixture = await Fixture.StartAsync(allowAnonymousUpload: true);
        using var client = fixture.CreateClient();

        var response = await client.PutAsync("/api/upload?path=anon.txt",
            new ByteArrayContent(Encoding.UTF8.GetBytes("anon")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "anon.txt")));
    }

    [Fact]
    public async Task Zips_folder_with_utf8_names()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/api/zip?path=sub");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.Contains("sub/a.txt", names);
        Assert.Contains(names, name => name.Contains("中文", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Zip_ticket_is_single_use()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var ticketResponse = await PostJsonAsync(client, "/api/zip-ticket",
            new { @base = "", paths = new[] { "hello.txt" } });
        Assert.Equal(HttpStatusCode.OK, ticketResponse.StatusCode);
        using var ticketJson = await ReadJsonAsync(ticketResponse);
        var ticket = ticketJson.RootElement.GetProperty("ticket").GetString();
        Assert.False(string.IsNullOrWhiteSpace(ticket));

        var first = await client.GetAsync("/api/zip?ticket=" + Uri.EscapeDataString(ticket!));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await using (var stream = await first.Content.ReadAsStreamAsync())
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            Assert.Contains("hello.txt", archive.Entries.Select(entry => entry.FullName));
        }

        var second = await client.GetAsync("/api/zip?ticket=" + Uri.EscapeDataString(ticket!));
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
    }

    [Fact]
    public async Task Zip_ticket_head_does_not_consume_ticket()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var ticketResponse = await PostJsonAsync(client, "/api/zip-ticket",
            new { @base = "", paths = new[] { "hello.txt" } });
        Assert.Equal(HttpStatusCode.OK, ticketResponse.StatusCode);
        using var ticketJson = await ReadJsonAsync(ticketResponse);
        var ticket = ticketJson.RootElement.GetProperty("ticket").GetString()!;

        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head,
            "/api/zip?ticket=" + Uri.EscapeDataString(ticket)));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);

        var get = await client.GetAsync("/api/zip?ticket=" + Uri.EscapeDataString(ticket));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
    }

    [Fact]
    public async Task Stops_and_reports_stopped_status()
    {
        var fixture = await Fixture.StartAsync();
        try
        {
            Assert.True(fixture.Host.Status.Running);
            await fixture.Host.StopAsync();
            Assert.False(fixture.Host.Status.Running);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string path,
        object payload)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8,
            "application/json");
        return await client.PostAsync(path, content);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public const string Password = "secret123";

        private Fixture(string root, FileServerHost host)
        {
            Root = root;
            Host = host;
        }

        public string Root { get; }
        public FileServerHost Host { get; }

        public static async Task<Fixture> StartAsync(bool allowAnonymousUpload = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "litssh-fs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "hello.txt"), "hello world");
            var sub = Path.Combine(root, "sub");
            Directory.CreateDirectory(sub);
            await File.WriteAllTextAsync(Path.Combine(sub, "a.txt"), "aaa");
            await File.WriteAllTextAsync(Path.Combine(sub, "中文.txt"), "unicode");

            var options = new FileServerOptions
            {
                BindAddress = "127.0.0.1",
                Port = FreePort(),
                RootDirectory = root,
                TemporaryEnableMinutes = 0,
                AllowUpload = true,
                AllowAnonymousUpload = allowAnonymousUpload,
                MaxConcurrentRequests = 16,
                MaxConcurrentUploads = 2,
                SessionMinutes = 60
            };
            if (!allowAnonymousUpload)
                options.SetPassword(Password);

            var host = new FileServerHost();
            await host.StartAsync(options);
            return new Fixture(root, host);
        }

        public HttpClient CreateClient()
        {
            var port = Host.Status.Endpoint!.TrimEnd('/');
            var handler = new HttpClientHandler
            {
                UseCookies = true,
                CookieContainer = new CookieContainer(),
                AllowAutoRedirect = false
            };
            return new HttpClient(handler) { BaseAddress = new Uri(port + "/") };
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            try { Directory.Delete(Root, recursive: true); } catch { /* ignore */ }
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }
}
