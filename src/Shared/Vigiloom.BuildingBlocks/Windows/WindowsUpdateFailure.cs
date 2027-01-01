namespace Vigiloom.BuildingBlocks.Windows;

/// <summary>Only controlled stage names and numeric codes. Never include update content or exception messages.</summary>
public sealed record WindowsUpdateFailure(string Stage, string Reason, long ElapsedMs, int? HResult = null, int? ResultCode = null)
{
    public override string ToString() =>
        $"Stage={Stage} Reason={Reason} ElapsedMs={ElapsedMs}" +
        (HResult is int hr ? $" HRESULT=0x{hr:X8}" : "") +
        (ResultCode is int code ? $" ResultCode={code}" : "");
}
