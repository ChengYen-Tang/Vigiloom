using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Infrastructure.Security;

// Resources and HostMonitoring share the platform key ring. A copied ciphertext
// cannot be used against a different host or another device.
public static class EsxiCredentials
{
    private static IDataProtector Protector(IDataProtectionProvider keys, Guid deviceId, string address) =>
        keys.CreateProtector("Vigiloom.Esxi.v1", deviceId.ToString("D"), address);

    public static byte[] Seal(IDataProtectionProvider keys, Guid deviceId, string address, EsxiLogin login) =>
        Protector(keys, deviceId, address).Protect(JsonSerializer.SerializeToUtf8Bytes(login));

    public static EsxiLogin Open(IDataProtectionProvider keys, EsxiTarget target) =>
        JsonSerializer.Deserialize<EsxiLogin>(Protector(keys, target.DeviceId, target.Address).Unprotect(target.Credentials))
            ?? throw new InvalidDataException("Invalid host credential.");
}
