namespace DesktopOrganizer.Core;

/// <summary>
/// 启动身份：判断两个入口是不是同一个程序。
/// 机器级与用户级开始菜单经常各放一份同名快捷方式（目标相同、工作目录不同），
/// 或同一程序同时存在桌面副本与注册表入口；面板和搜索都必须把它们折叠成一条。
/// </summary>
public static class LaunchIdentity
{
    /// <summary>
    /// 返回合并键；缺少显示名或无法识别启动目标时返回 null，表示不参与合并。
    /// <paramref name="hasArguments"/> 为 true 时额外区分一份，因为带参数的入口
    /// 无法只凭目标推断真实启动方式（例如同一 exe 的不同配置档）。
    /// </summary>
    public static string? Of(string? name, string? entryPath, string? targetPath, string? appUserModelId,
        bool hasArguments = false)
    {
        var displayName = NormalizeName(name);
        if (displayName.Length == 0) return null;

        string identity;
        if (!string.IsNullOrWhiteSpace(appUserModelId)) identity = "appid:" + Normalize(appUserModelId);
        else if (!string.IsNullOrWhiteSpace(targetPath)) identity = "target:" + Normalize(targetPath);
        else if (!string.IsNullOrWhiteSpace(entryPath)) identity = "entry:" + Normalize(entryPath);
        else return null;

        return (hasArguments ? identity + "|args" : identity) + "\u0000" + displayName.ToUpperInvariant();
    }

    private static string Normalize(string value) => value.Trim().Trim('"').Replace('/', '\\').ToUpperInvariant();

    private static string NormalizeName(string? name) => string.Join(' ',
        (name ?? string.Empty).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
