using G9SyncData.Client.Sqlite.SnapshotFiles;
using G9SyncData.Protocol;
using G9SyncData.Protocol.RowBatch;
using Microsoft.Data.Sqlite;

namespace G9SyncData.Tests.Client;

/// <summary>
///     ADR-0086: a snapshot file's version table carries each row's reconciliation bucket × 256 + cell and its row hash beside its version,
///     computed by the server exactly as <see cref="G9CSyncDigest" /> computes them, so a device that applies the file never hashes its rows.
/// </summary>
public sealed class SnapshotFileWriterHashTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "g9sync-tests", Guid.NewGuid().ToString("N") + ".sqlite");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public void The_version_table_holds_each_rows_bucket_and_hash_as_the_digest_computes_them()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var keys = Enumerable.Range(0, 400).Select(i => Guid.Parse($"0000abcd-0000-4000-8000-{i:x12}")).ToArray();
        using (var writer = new G9CSnapshotFileWriter(_path, new G9DtSnapshotFileStorage()))
        {
            var shape = new G9DtSnapshotFileTable
            {
                TableId = 3, LocalName = "Pot", KeyColumn = "Id", KeyType = G9ESyncColumnType.Guid,
                Columns = [new G9DtColumnModel { Name = "Code", Type = G9ESyncColumnType.String }]
            };
            writer.AddTable("farm.Pot", shape, shape.Columns);
            using var frame = new G9CRowBatchWriter();
            frame.BeginSection(G9ERowBatchOp.Upsert, 3, G9ESyncColumnType.Guid, [G9ESyncColumnType.String]);
            for (var i = 0; i < keys.Length; i++)
            {
                frame.BeginRow(keys[i], 100 + i);
                frame.WriteString("P" + i);
                frame.EndRow();
            }

            frame.EndSection();
            Assert.Equal(keys.Length, writer.WriteFrame(frame.ToFrame(G9ECompression.None)));
            writer.Complete();
        }

        using var connection = new SqliteConnection("Data Source=" + _path + ";Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rid, ver, bkt, rh FROM g9snap_ver_3 ORDER BY rid";
        using var reader = command.ExecuteReader();
        var i2 = 0;
        while (reader.Read())
        {
            var key = keys[i2].ToString("D");
            Assert.Equal(100L + i2, reader.GetInt64(1));
            Assert.Equal(G9CSyncDigest.GetBucketAndCell(key), reader.GetInt32(2));
            Assert.Equal(G9CSyncDigest.GetRowHash(key, 100L + i2), reader.GetInt64(3));
            i2++;
        }

        Assert.Equal(keys.Length, i2);
    }
}
