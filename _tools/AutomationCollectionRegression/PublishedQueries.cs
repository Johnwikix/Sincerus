using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using SQLite;

internal static class PublishedQueries
{
    // --verify-publish <fresh Sincerus.dll> runs the trimmed host's shared queries, export service and generated JSON.
    // Inject the same private in-memory database without initializing user-facing library services.
    internal static async Task VerifyAsync(string dll, SQLiteAsyncConnection connection)
    {
        string file = Path.GetFullPath(dll);
        string directory = Path.GetDirectoryName(file)!;
        AssemblyLoadContext.Default.Resolving += Resolve;
        try
        {
            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(file);
            const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
            Type AutomationType(string name) => assembly.GetType("WinUIMusicPlayer.Services.Automation." + name, true)!;
            var context = (JsonSerializerContext)AutomationType("AutomationJson").GetProperty("Default")!.GetValue(null)!;
            object Parse(string type, string json) => JsonSerializer.Deserialize(json, AutomationType(type), context)!;
            Type databaseType = assembly.GetType("WinUIMusicPlayer.Services.MusicDatabaseService", true)!;
            object database = RuntimeHelpers.GetUninitializedObject(databaseType);
            databaseType.GetField("_dbConnection", instance)!.SetValue(database, connection);
            object playlists = Activator.CreateInstance(AutomationType("PlaylistAutomationService"), database, null)!;
            object grant = Parse("Registration", """{"access":2,"policy":{"writeUntil":4102444800}}""");

            JsonElement Read(string json)
            {
                object query = Parse("Query", json);
                object? result = null;
                var db = connection.GetConnection();
                db.RunInTransaction(() =>
                {
                    var execute = AutomationType("AutomationCollectionQueries").GetMethod("Execute", BindingFlags.NonPublic | BindingFlags.Static)!;
                    result = execute.Invoke(null, [db.Handle, query, grant, CancellationToken.None]);
                });
                return JsonSerializer.SerializeToElement(result, result!.GetType(), context);
            }

            async Task<JsonElement> ExportAsync(string command, CancellationToken token = default)
            {
                object[] arguments = [Parse("PlaylistCommand", command), grant, token];
                var task = (Task)playlists.GetType().GetMethod("ExecuteAsync", instance)!.Invoke(playlists, arguments)!;
                await task;
                object reply = task.GetType().GetProperty("Result")!.GetValue(task)!;
                return JsonSerializer.SerializeToElement(reply, reply.GetType(), context);
            }

            var get = Read("""{"command":"playlists","playlist":{"action":"get","playlistId":1}}""");
            var page = get.GetProperty("playlist");
            var tracks = page.GetProperty("tracks");
            var list = Read("""{"command":"playlists","playlist":{"action":"list","search":"中文é_%","limit":1}}""");
            var export = await ExportAsync("""{"action":"export-m3u8","playlistId":1}""");
            var liked = Read("""{"command":"favorites","favorites":{"action":"list","search":"中文é_%"}}""");
            var versions = Read("""{"command":"versions","versions":{"action":"list"}}""");
            var members = Read("""{"command":"versions","versions":{"action":"get","musicId":11}}""");
            if (page.GetProperty("totalTracks").GetInt32() != 6 ||
                page.GetProperty("playlist").GetProperty("remoteBindings")[0].GetProperty("remoteGuid").GetString() != "remote" ||
                tracks[0].GetProperty("musicId").GetInt32() != 10 || tracks[0].GetProperty("resolvedMusicId").GetInt32() != 11 ||
                tracks[1].GetProperty("resolvedMusicId").GetInt32() != 10 || tracks[2].GetProperty("entryId").GetInt32() != 106 ||
                !tracks[3].GetProperty("isUnavailable").GetBoolean() || tracks[3].TryGetProperty("resolvedMusicId", out _) ||
                list.GetProperty("playlist").GetProperty("totalPlaylists").GetInt32() != 2 ||
                !export.GetProperty("playlist").GetProperty("export").GetProperty("content").GetString()!.Contains("stop-time=3.000000") ||
                versions.GetProperty("versions").GetProperty("total").GetInt32() != 3 ||
                !members.GetProperty("versions").GetProperty("group").GetProperty("members")[1].GetProperty("isPreferred").GetBoolean() ||
                liked.GetProperty("favorites").GetProperty("items")[0].GetProperty("musicId").GetInt32() != 11)
                throw new InvalidOperationException("Published automation response mismatch");
            Console.WriteLine("PASS published five shared collection queries, M3U8 export and AutomationJson " + file);

            var db = connection.GetConnection();
            db.Execute("""
                WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<4096)
                INSERT INTO PlayListMusic(PlayListId,MusicId,SongId,RequestedMusicId,[Order]) SELECT 1,10,1,10,n FROM seq
                """);
            var scratch = Directory.CreateTempSubdirectory("sincerus-export-");
            string target = Path.Combine(scratch.FullName, "existing.m3u8");
            const string original = "#EXTM3U\r\noriginal.flac\r\n";
            try
            {
                await File.WriteAllTextAsync(target, original);
                string command = JsonSerializer.Serialize(new { action = "export-m3u8", playlistId = 1, outputPath = target, overwrite = true });
                foreach (bool cancel in new[] { false, true })
                {
                    using var cancellation = new CancellationTokenSource();
                    using var fault = new StatementInterruption(db,
                        cancel ? "SELECT COUNT(*) FROM PlayListMusic" : "SELECT p.Id AS EntryId", cancel ? cancellation : null);
                    try
                    {
                        await ExportAsync(command, cancellation.Token);
                        throw new InvalidOperationException("Incomplete export unexpectedly succeeded");
                    }
                    catch (InvalidDataException ex) when (!cancel && fault.Triggered && ex.Message == "storage_error") { }
                    catch (OperationCanceledException) when (cancel && cancellation.IsCancellationRequested) { }
                    if (await File.ReadAllTextAsync(target) != original || scratch.EnumerateFiles().Count() != 1)
                        throw new InvalidOperationException("Interrupted export changed the target or left a temporary file");
                }

                var retry = await ExportAsync(command);
                if (retry.GetProperty("playlist").GetProperty("export").GetProperty("entryCount").GetInt32() != 4100 ||
                    !(await File.ReadAllTextAsync(target)).Contains("stop-time=3.000000") || scratch.EnumerateFiles().Count() != 1)
                    throw new InvalidOperationException("Retry did not export the complete playlist");
                Console.WriteLine("PASS published export preserves target on interruption and cancellation, retries cleanly");
            }
            finally
            {
                scratch.Delete(recursive: true);
            }
        }
        finally
        {
            AssemblyLoadContext.Default.Resolving -= Resolve;
        }

        Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
        {
            string candidate = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        }
    }
}
