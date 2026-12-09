using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

internal sealed class PingCatalog(IDbContextFactory<ResourcesDbContext> contexts)
{
    internal async Task<PingCatalogResult> ReadAsync(byte[]? previous, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        // A matching fingerprint needs no payload. When sending one, keep its reads in
        // the same transaction so a concurrent mutation cannot pair a revision with other data.
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        byte[] fingerprint = await FingerprintAsync(db, transaction.GetDbTransaction(), token);
        PingDeviceSnapshot[]? devices = fingerprint.AsSpan().SequenceEqual(previous)
            ? null : await DevicePingSource.LoadCatalogAsync(db, token);
        await transaction.CommitAsync(token);
        return new(Convert.ToHexString(fingerprint), devices);
    }

    private static async Task<byte[]> FingerprintAsync(ResourcesDbContext db, DbTransaction transaction, CancellationToken token)
    {
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT d.Id, d.Version, d.Address FROM resources.Devices d
            WHERE d.IsEnabled = 1 AND d.IsArchived = 0 ORDER BY d.RowId;
            SELECT t.DeviceId, t.Address FROM resources.DeviceTargets t ORDER BY t.DeviceId, t.Address;
            """;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] rowVersion = new byte[8];
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            reader.GetBytes(1, 0, rowVersion, 0, rowVersion.Length);
            Append(hash, reader.GetGuid(0), rowVersion, reader.GetString(2));
        }
        await reader.NextResultAsync(token);
        while (await reader.ReadAsync(token)) Append(hash, reader.GetGuid(0), [], reader.GetString(1));
        return hash.GetHashAndReset();
    }

    private static void Append(IncrementalHash hash, Guid id, ReadOnlySpan<byte> version, string address)
    {
        const int addressOffset = 21;
        // SQL caps addresses at 253 UTF-16 code units. Prefix both record type and address length.
        Span<byte> bytes = stackalloc byte[addressOffset + version.Length + address.Length * 2];
        bytes[0] = (byte)version.Length;
        id.TryWriteBytes(bytes[1..17]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[17..addressOffset], address.Length);
        version.CopyTo(bytes[addressOffset..]);
        Encoding.Unicode.GetBytes(address, bytes[(addressOffset + version.Length)..]);
        hash.AppendData(bytes);
    }
}

internal sealed record PingCatalogResult(string Revision, PingDeviceSnapshot[]? Devices);
