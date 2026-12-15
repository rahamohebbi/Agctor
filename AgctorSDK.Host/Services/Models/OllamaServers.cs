using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgctorSDK.Core.Ollama;

namespace AgctorSDK.Host.Services.Models;

public sealed record OllamaServer(string Name, string Url)
{
    // A changed destination gets a different identity. Stale browser selections must never send code to it.
    public string Id => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Url)))[..24];
    public static OllamaServer Create(string name, string url)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 60 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a server name of up to 60 characters.");
        if (string.IsNullOrWhiteSpace(url) || url.Length > 1024 || url.Any(char.IsControl) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(uri.Host) || uri.Port == 0 || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new ArgumentException("Enter an HTTP or HTTPS base URL without credentials, query or fragment.");
        return new(name.Trim(), uri.AbsoluteUri.TrimEnd('/'));
    }
}

public sealed record OllamaChoice(string ServerId, string Model);
public sealed record OllamaSettings(OllamaServer[] Servers, OllamaChoice Application, OllamaChoice? Coding)
{
    public OllamaChoice EffectiveCoding => Coding ?? Application;
    public OllamaServer Find(string id) => Servers.FirstOrDefault(s => s.Id == id)
        ?? throw new ArgumentException("This Ollama server has changed or was removed. Refresh the server list.");
}

/// <summary>Private machine settings. The existing runtime remains authoritative for the application default.</summary>
public sealed class OllamaServers(IHostEnvironment environment, IConfiguration config)
{
    private sealed record Saved(OllamaServer[] Servers, OllamaChoice? Coding);
    private readonly string _path = Path.GetFullPath(config["Agctor:LLM:ServersPath"] ??
        Path.Combine(environment.ContentRootPath, "appsettings.ollama.local.json"));
    private readonly object _gate = new();

    public OllamaSettings Read()
    {
        lock (_gate)
        {
            var (url, model) = OllamaRuntimeConfiguration.GetDefaults();
            var host = new Uri(url).Host;
            var current = OllamaServer.Create(host[..Math.Min(host.Length, 60)], url);
            var saved = File.Exists(_path)
                ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(_path), JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("Invalid Ollama settings.")
                : new Saved([new("Local", OllamaRuntimeConfiguration.DefaultOllamaApiUrl)], null);
            var servers = saved.Servers.Select(s => OllamaServer.Create(s.Name, s.Url)).ToList();
            if (!servers.Any(s => s.Id == current.Id)) servers.Add(current);
            var settings = new OllamaSettings(servers.ToArray(), new(current.Id, model), saved.Coding);
            if (settings.Coding != null) settings.Find(settings.Coding.ServerId);
            return settings;
        }
    }

    public OllamaServer Save(string? id, string name, string url)
    {
        var server = OllamaServer.Create(name, url);
        lock (_gate)
        {
            var settings = Read();
            if (id != null) settings.Find(id);
            if (id != server.Id && id == settings.Application.ServerId)
                throw new ArgumentException("Add the new server and switch the app default before changing this URL.");
            if (settings.Servers.Any(s => s.Id != id && (s.Id == server.Id ||
                s.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase))))
                throw new ArgumentException("That server name or URL is already saved.");
            var servers = settings.Servers.Where(s => s.Id != id).Append(server).ToArray();
            var coding = settings.Coding;
            if (coding != null && coding.ServerId == id) coding = coding with { ServerId = server.Id };
            Write(servers, coding);
            return server;
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            var settings = Read();
            settings.Find(id);
            if (settings.Application.ServerId == id || settings.Coding?.ServerId == id)
                throw new ArgumentException("Choose another default before removing this server.");
            Write(settings.Servers.Where(s => s.Id != id).ToArray(), settings.Coding);
        }
    }

    public OllamaServer RememberApplicationSwitch(string id)
    {
        lock (_gate)
        {
            var settings = Read();
            var server = settings.Find(id);
            Write(settings.Servers, settings.Coding);
            return server;
        }
    }

    public void SetCoding(OllamaChoice? choice)
    {
        lock (_gate)
        {
            var settings = Read();
            if (choice != null)
            {
                settings.Find(choice.ServerId);
                ValidateChoice(choice);
            }
            Write(settings.Servers, choice);
        }
    }

    public static void ValidateChoice(OllamaChoice choice)
    {
        if (string.IsNullOrWhiteSpace(choice.Model) || choice.Model.Length > 160 ||
            choice.Model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new ArgumentException("Choose a valid model.");
    }

    private void Write(OllamaServer[] servers, OllamaChoice? coding)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(servers, coding),
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, IgnoreReadOnlyProperties = true }));
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
