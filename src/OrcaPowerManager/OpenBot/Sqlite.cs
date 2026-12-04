using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace OrcaPowerManager.OpenBot;

// Windows supplies winsqlite3.dll. Opening without CREATE or READWRITE also protects the live WAL database.
internal sealed class Sqlite : IDisposable
{
    private const string Library = "winsqlite3.dll";
    private IntPtr _database;

    public Sqlite(string path, bool readOnly = true)
    {
        int result = Open(path, out _database, readOnly ? 1 : 6, IntPtr.Zero);
        if (result != 0)
        {
            Dispose();
            throw new SqliteFailure(result);
        }
        if (readOnly && IsReadOnly(_database, "main") != 1)
        {
            Dispose();
            throw new SqliteFailure(8);
        }
    }

    public IEnumerable<string?[]> Query(string sql, int columns)
    {
        int result = Prepare(_database, sql, -1, out var statement, IntPtr.Zero);
        if (result != 0)
            throw new SqliteFailure(result);

        try
        {
            while ((result = Step(statement)) == 100)
            {
                var row = new string?[columns];
                for (int i = 0; i < columns; i++)
                    row[i] = Marshal.PtrToStringUTF8(ColumnText(statement, i));
                yield return row;
            }
            if (result != 101)
                throw new SqliteFailure(result);
        }
        finally
        {
            FinalizeStatement(statement);
        }
    }

    public int Execute(string sql)
    {
        int result = Exec(_database, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (result != 0)
            throw new SqliteFailure(result);
        return result;
    }

    public void Dispose()
    {
        if (_database == IntPtr.Zero)
            return;
        Close(_database);
        _database = IntPtr.Zero;
    }

    [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);

    [DllImport(Library, EntryPoint = "sqlite3_db_readonly", CallingConvention = CallingConvention.Cdecl)]
    private static extern int IsReadOnly(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string schema);

    [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);

    [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(IntPtr statement);

    [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnText(IntPtr statement, int column);

    [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(IntPtr statement);

    [DllImport(Library, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, IntPtr error);

    [DllImport(Library, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(IntPtr database);
}

internal sealed class SqliteFailure(int code) : Exception
{
    public int Code { get; } = code;
}
