using System.Text.Json;
using System.Text.Json.Serialization;
using SQLitePCL;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal sealed record ProbeResult(string Code, int? Schema = null, int? SongSchema = null, string? Source = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProbeResult))]
internal partial class ProbeJson : JsonSerializerContext;

internal static class Program
{
    private static int Main(string[] args)
    {
#if !LIBRARY_PROBE_HARNESS
        if (args is ["mcp", ..]) return McpServer.RunAsync(args).GetAwaiter().GetResult();
        if (args is not ["library", "probe"]) return Commands.RunAsync(args).GetAwaiter().GetResult();
#endif
        ProbeResult result;
        try { result = Run(args); }
        catch (InvalidDataException ex) { result = new(ex.Message); }
        catch (UnauthorizedAccessException) { result = new("access_denied"); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { result = new("owner_busy"); }
        catch (IOException) { result = new("storage_error"); }
        catch (DllNotFoundException) { result = new("sqlite_unavailable"); }
        catch (JsonException) { result = new("access_denied"); }

        // 在两个文件句柄与 SQLite 都关闭后才允许 stdout 阻塞。
        Console.WriteLine(JsonSerializer.Serialize(result, ProbeJson.Default.ProbeResult));
        return result.Code switch
        {
            "ok" => 0,
            "invalid_arguments" => 2,
            "access_denied" or "package_required" => 3,
            "owner_busy" => 4,
            "storage_error" or "sqlite_unavailable" => 8,
            _ => 6
        };
    }

    private static ProbeResult Run(string[] args)
    {
#if LIBRARY_PROBE_HARNESS
        if (args is not ["library", "probe"] and not ["library", "probe", "--hold"]) return new("invalid_arguments");
        // 仅回归构建使用当前夹具目录。正式构建不接受替代路径。
        var location = new LibraryLocation(Path.GetFullPath("preferred"), Path.GetFullPath("fallback"));
#else
        if (args is not ["library", "probe"]) return new("invalid_arguments");
        LibraryLocation location;
        Registration registration;
        try
        {
            if (!Commands.InPackage())
                return new("package_required");
            location = LibraryLocation.ForUser(AutomationIdentity.Local);
            registration = AutomationIdentity.Load(location.Local) ?? throw new UnauthorizedAccessException();
            if (registration.PackageFamily != AutomationIdentity.Family || registration.Access is < 1 or > 2)
                throw new UnauthorizedAccessException();
        }
        catch (InvalidOperationException) { return new("package_required"); }
        catch (System.Runtime.InteropServices.COMException) { return new("package_required"); }
#endif
#if LIBRARY_PROBE_HARNESS
        using var lease = LibraryOwnership.TryAcquireOffline(location);
#else
        using var lease = LibraryOwnership.TryAcquireOffline(location, path =>
        {
            if (registration.PhysicalKey != AutomationIdentity.Key(path)) throw new UnauthorizedAccessException();
        });
#endif
        if (lease is null) return new("owner_busy");
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        var result = LibraryProbe.Read(lease.ActivePath);
#if LIBRARY_PROBE_HARNESS
        if (args.Length == 3)
        {
            Console.WriteLine("OFFLINE_HELD");
            Console.ReadLine();
        }
#endif
        return result;
    }
}
