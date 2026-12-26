using System;
using System.IO;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services;

internal static class ListeningSql
{
    internal static string ReadText(sqlite3_stmt statement, int column)
        => raw.sqlite3_column_text(statement, column).utf8_to_string() ?? string.Empty;

    internal static sqlite3_stmt Prepare(sqlite3 handle, string sql, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int result = raw.sqlite3_prepare_v2(handle, sql, out var statement);
        if (result == raw.SQLITE_OK) return statement;
        statement?.Dispose();
        Check(handle, result, token);
        throw new InvalidOperationException();
    }

    internal static void BindRange(sqlite3 handle, sqlite3_stmt statement, long start, long end, CancellationToken token)
    {
        Check(handle, raw.sqlite3_bind_int64(statement, 1, start), token);
        Check(handle, raw.sqlite3_bind_int64(statement, 2, end), token);
    }

    internal static bool Step(sqlite3 handle, sqlite3_stmt statement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int result = raw.sqlite3_step(statement);
        if (result == raw.SQLITE_ROW) return true;
        if (result != raw.SQLITE_DONE) Check(handle, result, token);
        return false;
    }

    internal static void Check(sqlite3 handle, int result, CancellationToken token)
    {
        if (result == raw.SQLITE_OK) return;
        token.ThrowIfCancellationRequested();
        throw new IOException(raw.sqlite3_errmsg(handle).utf8_to_string());
    }
}
