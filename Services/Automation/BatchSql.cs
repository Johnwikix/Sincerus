using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

// 只传递固定语句和已验证的列名。写事务由两种宿主分别管理，语句不持有连接。
internal sealed class BatchSql : IDisposable
{
    private readonly sqlite3_stmt _statement;

    internal BatchSql(sqlite3 db, string sql, params object?[] values)
    {
        Check(raw.sqlite3_prepare_v2(db, sql, out _statement));
        try
        {
            for (int i = 0; i < values.Length; i++)
            {
                int index = i + 1;
                Check(values[i] switch
                {
                    null => raw.sqlite3_bind_null(_statement, index),
                    int number => raw.sqlite3_bind_int(_statement, index, number),
                    long number => raw.sqlite3_bind_int64(_statement, index, number),
                    string text => raw.sqlite3_bind_text(_statement, index, text),
                    _ => throw new ArgumentException("Unsupported parameter.")
                });
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static void Check(int code, CancellationToken token = default)
    {
        if (code == raw.SQLITE_OK) return;
        if ((code & 255) == raw.SQLITE_INTERRUPT && token.IsCancellationRequested)
            throw new OperationCanceledException(token);
        throw new InvalidDataException((code & 255) switch
        {
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => "owner_busy",
            raw.SQLITE_FULL => "storage_full",
            raw.SQLITE_CONSTRAINT => "constraint_failed",
            raw.SQLITE_READONLY or raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB => "recovery_required",
            _ => "storage_error"
        });
    }

    internal bool Next(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int result = raw.sqlite3_step(_statement);
        if (result == raw.SQLITE_ROW) return true;
        if (result == raw.SQLITE_DONE) return false;
        Check(result, token);
        return false;
    }

    internal string? Text(int i) => raw.sqlite3_column_type(_statement, i) == raw.SQLITE_NULL ? null :
        raw.sqlite3_column_text(_statement, i).utf8_to_string();
    internal int Int(int i) => raw.sqlite3_column_int(_statement, i);
    internal int? NullableInt(int i) => raw.sqlite3_column_type(_statement, i) == raw.SQLITE_NULL ? null : Int(i);
    internal ReadOnlySpan<byte> Blob(int i) => raw.sqlite3_column_blob(_statement, i);
    internal double Double(int i) => raw.sqlite3_column_double(_statement, i);
    internal long Number(int i) => raw.sqlite3_column_int64(_statement, i);
    public void Dispose() => _statement.Dispose();

    internal static string? Scalar(sqlite3 db, string sql, params object?[] args)
    {
        using var statement = new BatchSql(db, sql, args);
        return statement.Next() ? statement.Text(0) : null;
    }

    internal static int Execute(sqlite3 db, string sql, params object?[] args)
    {
        using var statement = new BatchSql(db, sql, args);
        if (statement.Next()) throw new InvalidDataException("storage_error");
        return raw.sqlite3_changes(db);
    }

    internal static void RequireOne(sqlite3 db, string sql, params object?[] args)
    {
        if (Execute(db, sql, args) != 1) throw new InvalidDataException("state_conflict");
    }
}
