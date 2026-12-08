using System.IO;
using System.Text.Json;
using DesktopOrganizer.Models;
using DesktopOrganizer.Services;

internal static partial class Program
{
    private static async Task VerifySettingsPersistence(string output)
    {
        Check(AppSettings.SettingsPath == Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DesktopOrganizer", "appsettings.json"), "Settings use the current Windows user's configuration directory");

        // 所有写入均隔离在本轮产物目录中，不触碰真实用户配置。
        var root = Path.Combine(output, "settings-fixtures-" + Guid.NewGuid().ToString("N"));
        var legacyPath = Path.Combine(root, "program", "appsettings.json");
        var userPath = Path.Combine(root, "user", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);

        var defaults = AppSettings.Load(userPath, legacyPath);
        await defaults.FlushPendingSavesAsync();
        Check(File.Exists(userPath) && defaults.LastSaveError is null,
            "First run creates the user configuration directory and saves defaults");
        Check(!File.Exists(legacyPath), "First run leaves the program directory untouched");

        var legacyJson = JsonSerializer.Serialize(new AppSettings
        {
            ThemeMode = "Dark",
            AccentPreferenceVersion = 1,
            HotKeyCombo = "Ctrl+Alt+K",
            QuickLaunchItems = [new ShortcutItem { Name = "Fixture", TargetPath = @"C:\Fixture\app.exe" }],
        });
        File.WriteAllText(legacyPath, legacyJson);
        var migratedPath = Path.Combine(root, "migrated", "appsettings.json");
        var migrated = AppSettings.Load(migratedPath, legacyPath);
        await migrated.FlushPendingSavesAsync();
        Check(migrated.ThemeMode == "Dark" && migrated.HotKeyCombo == "Ctrl+Alt+K"
            && migrated.QuickLaunchItems.Single().Name == "Fixture", "Migration retains preferences and quick launch entries");
        Check(File.Exists(migratedPath) && File.ReadAllText(legacyPath) == legacyJson,
            "Migration writes the user file while retaining the original legacy file");

        migrated.ThemeMode = "Light";
        Check(await migrated.SaveAsync(), "Subsequent preference changes save successfully");
        Check(JsonDocument.Parse(File.ReadAllText(migratedPath)).RootElement.GetProperty("ThemeMode").GetString() == "Light"
            && JsonDocument.Parse(File.ReadAllText(migratedPath + ".bak")).RootElement.GetProperty("ThemeMode").GetString() == "Dark",
            "Atomic saving keeps the prior configuration backup beside the user file");
        Check(AppSettings.Load(migratedPath, legacyPath).ThemeMode == "Light",
            "Existing user preferences take precedence over legacy preferences");
        Check(File.ReadAllText(legacyPath) == legacyJson && !File.Exists(legacyPath + ".bak"),
            "Subsequent saves do not change the legacy file or create legacy backups");

        var backupJson = File.ReadAllText(migratedPath + ".bak");
        var corruptText = "invalid json";
        File.WriteAllText(migratedPath, corruptText);
        var recovered = AppSettings.Load(migratedPath, legacyPath);
        Check(recovered.ThemeMode == "Dark", "A damaged user file recovers from its user backup");
        Check(await recovered.SaveAsync() && File.ReadAllText(migratedPath + ".bak") == backupJson,
            "Saving recovered preferences preserves the valid user backup");
        Check(Directory.GetFiles(Path.GetDirectoryName(migratedPath)!, "appsettings.json.corrupt.*")
            .Any(path => File.ReadAllText(path) == corruptText), "Recovery retains a copy of the damaged user file");

        var backupOnlyPath = Path.Combine(root, "backup-only", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(backupOnlyPath)!);
        File.WriteAllText(backupOnlyPath + ".bak", JsonSerializer.Serialize(new AppSettings { ThemeMode = "Light" }));
        var backupOnly = AppSettings.Load(backupOnlyPath, legacyPath);
        Check(backupOnly.ThemeMode == "Light" && await backupOnly.SaveAsync(),
            "An existing user backup takes precedence over the legacy configuration when the user main file is missing");

        var legacyBackupPath = Path.Combine(root, "legacy-backup", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyBackupPath)!);
        File.WriteAllText(legacyBackupPath, corruptText);
        File.WriteAllText(legacyBackupPath + ".bak", legacyJson);
        var backupMigrationPath = Path.Combine(root, "backup-migration", "appsettings.json");
        var backupMigration = AppSettings.Load(backupMigrationPath, legacyBackupPath);
        await backupMigration.FlushPendingSavesAsync();
        Check(backupMigration.ThemeMode == "Dark" && File.Exists(backupMigrationPath)
            && File.ReadAllText(legacyBackupPath) == corruptText
            && File.ReadAllText(legacyBackupPath + ".bak") == legacyJson,
            "A damaged legacy main file migrates from its backup and retains both original files");

        var blockedPath = Path.Combine(root, "damaged", "appsettings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(blockedPath)!);
        File.WriteAllText(blockedPath, corruptText);
        File.WriteAllText(blockedPath + ".bak", corruptText);
        var blocked = AppSettings.Load(blockedPath, legacyPath);
        Check(!await blocked.SaveAsync() && File.ReadAllText(blockedPath) == corruptText
            && File.ReadAllText(blockedPath + ".bak") == corruptText,
            "Damaged user files are protected without falling back to obsolete legacy preferences");
    }
}
