namespace DesktopOrganizer.Core;

/// <summary>一条已解析的 Windows UserAssist 记录，保留注册表来源供独立核对。</summary>
public sealed record SystemUsageEvidence(
    string RegistryPath,
    string ValueName,
    string Identity,
    long Count,
    DateTime LastUsedUtc);
