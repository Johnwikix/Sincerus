using SQLite;
using System;
using System.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer;

internal static class PlaylistStoreChecks
{
    public static void Run()
    {
        using var db = new SQLiteConnection(":memory:");
        db.CreateTable<PlayList>();
        db.Execute("INSERT INTO PlayList(Id, SortOrder, Name) VALUES (3,8,'A'),(2,1,'C'),(1,1,'B')");
        db.Execute("CREATE TABLE Writes (Id INTEGER)");
        db.Execute("CREATE TRIGGER Audit AFTER UPDATE OF SortOrder ON PlayList BEGIN INSERT INTO Writes VALUES(new.Id); END");

        bool Save(int[] expected, int[] target)
        {
            bool saved = false;
            db.RunInTransaction(() => saved = PlaylistOrderStore.TryUpdate(db, expected, target));
            return saved;
        }

        int Writes() => db.ExecuteScalar<int>("SELECT COUNT(*) FROM Writes");
        string Order() => string.Join(",", db.Query<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id")
            .Select(row => $"{row.Id}:{row.SortOrder}"));

        if (!Save([1, 2, 3], [1, 2, 3]) || Writes() != 0 || Order() != "1:1,2:1,3:8")
            throw new InvalidOperationException("A no-op normalized tied or gapped playlist order.");
        if (!Save([1, 2, 3], [2, 1, 3]) || Writes() != 2 || Order() != "2:1,1:2,3:3")
            throw new InvalidOperationException("The playlist transaction must update only changed rows.");
        if (Save([1, 2, 3], [3, 2, 1]) || Save([2, 1, 3], [3, 1, 1]) || Writes() != 2)
            throw new InvalidOperationException("Stale or invalid playlist order was accepted.");

        db.Execute("CREATE TRIGGER Fail BEFORE UPDATE OF SortOrder ON PlayList WHEN old.Id=1 BEGIN SELECT RAISE(ABORT, 'injected'); END");
        try
        {
            Save([2, 1, 3], [3, 2, 1]);
            throw new InvalidOperationException("Expected a database failure on the second playlist update.");
        }
        catch (SQLiteException error) when (error.Message.Contains("injected")) { }
        db.Execute("DROP TRIGGER Fail");
        if (Writes() != 2 || Order() != "2:1,1:2,3:3" || !Save([2, 1, 3], [3, 2, 1]) || Order() != "3:1,2:2,1:3")
            throw new InvalidOperationException("Playlist transaction did not roll back or retry.");
    }
}
