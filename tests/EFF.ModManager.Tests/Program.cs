using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnimeStudio.GUI;
using EffModManager;
using EffRepair;

var fixture = Path.Combine(Path.GetTempPath(), "effmm-tests-" + Guid.NewGuid().ToString("N"));
var game = Path.Combine(fixture, "game");
var mods = ModService.ModsRoot(game);
var input = Path.Combine(fixture, "sample-pack.zip");
Directory.CreateDirectory(mods);
Directory.CreateDirectory(Path.GetDirectoryName(input)!);

try
{
    if (args.Contains("--manager-update-apply"))
    {
        await VerifyManagerUpdateApplyTransaction(fixture);
        return;
    }
    await ActivityLogTests.RunAsync(fixture);
    VerifyEmptyResourceRootStartupSetting();
    VerifyManagerUpdateCacheLocation();
    await UpdateCheckTests.RunAsync();
    await VerifyManagerUpdateCache(fixture);
    await VerifyManagerUpdateApplyTransaction(fixture);
    VerifyUnpackedWorkspaceLookup(fixture);
    VerifySharedResourceSettings(fixture);
    VerifyLegacyMigrationBatch(fixture);
    VerifyFormat2RepairRequiresMigration(fixture);
    await VerifyLegacyMigrationDownloadsPublicIndexAsync(fixture);
    VerifyLegacyEffectPrefabParsing();
    VerifyLegacyMigrationToolExtraction(fixture);
    VerifyManualModFolderChanges(fixture);
    VerifyModServiceV2IniAndHotkeys(fixture);
    VerifyModRenameTransaction(fixture);
    VerifyCompiledModCacheMigration(fixture);
    VerifyExternalDllVersionDetection(fixture);
    await VerifyHistoricalIndexLookupAsync();
    Directory.CreateDirectory(Path.Combine(game, "Endfield_Data"));
    File.WriteAllText(Path.Combine(game, "Endfield.exe"), "game");
    File.WriteAllText(Path.Combine(game, "GameAssembly.dll"), "assembly");
    File.Copy(typeof(GameDiscovery).Assembly.Location, Path.Combine(game, "plugin", "eff.dll"));
    if (!GameDiscovery.IsGame(game) || DllInstallService.IsManaged(game))
        throw new InvalidOperationException("A valid game with an externally installed EFF DLL was rejected or incorrectly marked as managed.");
    if (DllInstallService.InstalledVersion(game) is null)
        throw new InvalidOperationException("The external EFF DLL was not detected before Mod management.");

    if (args.Contains("--github-dll"))
    {
        await VerifyOfficialDllInstallAsync(fixture);
        return;
    }
    if (args.Contains("--github-repair"))
    {
        await VerifyOfficialRepairAssetAsync(fixture);
        return;
    }
    if (args.Contains("--github-updates"))
    {
        await VerifyOfficialUpdateChecksAsync(fixture);
        return;
    }
    if (args.Contains("--live-repair"))
    {
        await VerifyLiveRepairAsync(fixture);
        return;
    }

    CreateZip(input, ("Example/mod.ini", "[Mod]\nid=ExampleOne\nname=Example Mod\nauthor=Test Author\nversion=1.2\ndescription=A test package\n[KeyForward]\nkey=NUMPAD1\ntype=cycle\n"),
        ("Example/meshes/example.mesh", "payload"));
    await ModService.ImportAsync(input, game, CancellationToken.None);
    var mod = Single(ModService.Scan(game));
    Equal("Example Mod", mod.Name, "INI display name");
    Equal("Test Author", mod.Author, "INI author");
    Equal("1.2", mod.Version, "INI version");
    Equal("NUMPAD1  ·  KeyForward", mod.Hotkeys.Single(), "INI hotkey");
    if (!mod.IsEnabled) throw new InvalidOperationException("New Mod was not enabled by default.");

    ModService.SetEnabled(mod, false);
    var disabled = Single(ModService.Scan(game));
    if (disabled.IsEnabled || File.Exists(Path.Combine(disabled.Folder, "mod.ini"))) throw new InvalidOperationException("Disable did not hide the runtime descriptor.");
    ModService.SetEnabled(disabled, true);
    if (!Single(ModService.Scan(game)).IsEnabled) throw new InvalidOperationException("Enable did not restore the runtime descriptor.");

    var firstDescriptor = File.ReadAllBytes(mod.IniPath);
    await ModService.ImportAsync(input, game, CancellationToken.None);
    var authorCopies = ModService.Scan(game).Where(item => item.Id == mod.Id).ToArray();
    if (authorCopies.Length != 2 || authorCopies.Select(item => item.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
        !firstDescriptor.SequenceEqual(File.ReadAllBytes(mod.IniPath)))
        throw new InvalidOperationException("Installing another author copy did not create an independent installation while preserving the first.");
    ModService.SetEnabled(authorCopies.Single(item => item.Folder != mod.Folder), false);
    if (!ModService.Scan(game).Single(item => item.Folder == mod.Folder).IsEnabled)
        throw new InvalidOperationException("Disabling an author copy disabled its other installation.");

    var multiCopyZip = Path.Combine(fixture, "same-author-targets.zip");
    CreateZip(multiCopyZip,
        ("TargetA/mod.ini", "[Mod]\nformat=3\nid=SharedWeapon\nname=Weapon A\n"),
        ("TargetA/textures/shared.dds", "first author copy"),
        ("TargetB/mod.ini", "[Mod]\nformat=3\nid=SharedWeapon\nname=Weapon B\n"),
        ("TargetB/textures/shared.dds", "second author copy"));
    await ModService.ImportAsync(multiCopyZip, game, CancellationToken.None);
    var sameAuthorTargets = ModService.Scan(game).Where(item => item.Id == "SharedWeapon").ToArray();
    if (sameAuthorTargets.Length != 2 ||
        sameAuthorTargets.Select(item => item.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2 ||
        sameAuthorTargets.Select(item => File.ReadAllText(Path.Combine(item.Folder, "textures", "shared.dds")))
            .Distinct(StringComparer.Ordinal).Count() != 2)
        throw new InvalidOperationException("A ZIP containing multiple same-ID installations lost an installation or mixed their resources.");
    ModService.SetEnabled(sameAuthorTargets[0], false);
    if (!ModService.Scan(game).Single(item => item.Folder == sameAuthorTargets[1].Folder).IsEnabled)
        throw new InvalidOperationException("Toggling a same-ID package entry changed another installation in that ZIP.");

    var unsafeZip = Path.Combine(fixture, "unsafe.zip");
    CreateZip(unsafeZip, ("../escaped.txt", "outside"), ("Pack/mod.ini", "[Mod]\nid=Unsafe"));
    var unsafeRejected = false;
    try { await ModService.ImportAsync(unsafeZip, game, CancellationToken.None); }
    catch (InvalidDataException) { unsafeRejected = true; }
    if (!unsafeRejected || File.Exists(Path.Combine(fixture, "escaped.txt"))) throw new InvalidOperationException("ZIP path traversal was not rejected.");

    var parent = Path.Combine(mods, "Nested");
    Directory.CreateDirectory(Path.Combine(parent, "Child"));
    File.WriteAllText(Path.Combine(parent, "mod.ini"), "[Mod]\nid=Parent");
    File.WriteAllText(Path.Combine(parent, "Child", "mod.ini"), "[Mod]\nid=Child");
    var nested = ModService.Scan(game);
    var parentMod = nested.Single(item => item.Id == "Parent");
    var deleteProtected = false;
    try { ModService.Delete(parentMod, nested); }
    catch (IOException) { deleteProtected = true; }
    if (!deleteProtected) throw new InvalidOperationException("Deleting a parent package removed a nested Mod.");
    Directory.Delete(parent, true);

    Console.WriteLine("PASS: ZIP install, metadata, enable/disable, independent author copies, path traversal, and nested deletion protection.");
}
finally
{
    var dllTestState = SettingsStore.DllStatePath(Path.Combine(fixture, "fake-game"));
    var dllTestInstall = Path.GetDirectoryName(dllTestState)!;
    if (Directory.Exists(dllTestInstall)) Directory.Delete(dllTestInstall, true);
    if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
}

static ModEntry Single(IEnumerable<ModEntry> items) => items.Single();
static void VerifyEmptyResourceRootStartupSetting()
{
    var legacy = Path.Combine(Path.GetTempPath(), "EFF", "Resources");
    foreach (var value in new string?[] { null, "", "   " })
        if (SettingsStore.IsLegacyResourceRoot(value, legacy))
            throw new InvalidOperationException("An empty resource root was treated as the legacy path.");
    if (!SettingsStore.IsLegacyResourceRoot(legacy, legacy))
        throw new InvalidOperationException("The legacy resource path was not recognized.");
    Console.WriteLine("PASS: blank shared-resource settings do not fail MainWindow path initialization.");
}

static async Task VerifyManagerUpdateCache(string fixtureRoot)
{
    var package = Path.Combine(fixtureRoot, "manager-update.zip");
    var bytes = Encoding.UTF8.GetBytes("verified manager update fixture");
    await File.WriteAllBytesAsync(package, bytes);
    var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    var asset = new GitHubAsset { name = "EFF-Mod-Manager-v0.2.2-win-x64.zip", size = bytes.Length, digest = "sha256:" + digest };
    if (!await GitHubReleaseService.IsVerifiedAssetFileAsync(asset, package, CancellationToken.None))
        throw new InvalidOperationException("A matching cached Manager update package was not reused.");
    asset.digest = "sha256:" + new string('0', 64);
    if (await GitHubReleaseService.IsVerifiedAssetFileAsync(asset, package, CancellationToken.None))
        throw new InvalidOperationException("A cached Manager update package with the wrong digest was reused.");
    asset.digest = null;
    if (await GitHubReleaseService.IsVerifiedAssetFileAsync(asset, package, CancellationToken.None))
        throw new InvalidOperationException("A cached Manager update package without a publisher digest was reused.");

    var writable = Path.Combine(fixtureRoot, "manager-writable-install");
    Directory.CreateDirectory(writable);
    ManagerUpdateService.EnsureInstallRootWritable(writable);
    var notDirectory = Path.Combine(fixtureRoot, "manager-install-file");
    File.WriteAllText(notDirectory, "not a directory");
    var rejected = false;
    try { ManagerUpdateService.EnsureInstallRootWritable(notDirectory); }
    catch (IOException) { rejected = true; }
    catch (UnauthorizedAccessException) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("An unwritable Manager install target passed the preflight check.");
    Console.WriteLine("PASS: Manager update reuses only size-and-SHA-256-verified packages and checks install write access before shutdown.");
}

static void VerifyManagerUpdateCacheLocation()
{
    var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    if (string.IsNullOrWhiteSpace(systemRoot))
        systemRoot = Environment.GetEnvironmentVariable("SystemDrive") + Path.DirectorySeparatorChar;
    var alternateRoot = string.Equals(systemRoot, "Z:\\", StringComparison.OrdinalIgnoreCase) ? "Y:\\" : "Z:\\";
    var systemResources = Path.Combine(systemRoot!, "resource-root");
    var externalGame = Path.Combine(alternateRoot, "Games", "Endfield");
    var fallback = ManagerUpdateService.ResolveCacheRoot(systemResources, externalGame);
    if (!fallback.StartsWith(Path.GetFullPath(externalGame), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Manager update cache did not fall back to the game drive when its resource root was on the system drive.");

    var externalResources = Path.Combine(alternateRoot, "EFF-Resources");
    var preferred = ManagerUpdateService.ResolveCacheRoot(externalResources, externalGame);
    var expected = Path.Combine(Path.GetFullPath(externalResources), ".effmm-cache", "manager-update");
    if (!string.Equals(preferred, expected, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Manager update cache did not use the selected external resource root.");

    var rejected = false;
    try { ManagerUpdateService.ResolveCacheRoot(systemResources, Path.Combine(systemRoot!, "Games", "Endfield")); }
    catch (IOException) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("Manager update cache accepted a system-drive-only configuration.");
    Console.WriteLine("PASS: Manager update downloads and staging resolve to a non-system drive.");
}

static void VerifyManualModFolderChanges(string fixtureRoot)
{
    var game = Path.Combine(fixtureRoot, "manual-mod-folder-game");
    var mod = Path.Combine(ModService.ModsRoot(game), "ManualMod");
    Directory.CreateDirectory(mod);
    File.WriteAllText(Path.Combine(mod, "mod.ini"), "[Mod]\nid=ManualMod\nname=Manual Mod\nformat=3\n");
    if (ModService.Scan(game).Single().Id != "ManualMod")
        throw new InvalidOperationException("A manually added Mod folder did not appear in a fresh scan.");
    Directory.Delete(mod, true);
    if (ModService.Scan(game).Count != 0)
        throw new InvalidOperationException("A manually deleted Mod folder remained in a fresh scan.");
    Console.WriteLine("PASS: a fresh Mod scan reflects folders added or removed outside the manager.");
}

static void VerifyModServiceV2IniAndHotkeys(string fixtureRoot)
{
    var game = Path.Combine(fixtureRoot, "v2-ini-game");
    var folder = Path.Combine(ModService.ModsRoot(game), "V2Mod");
    Directory.CreateDirectory(folder);
    var iniPath = Path.Combine(folder, "mod.ini");
    File.WriteAllText(iniPath,
        "[Mod]\nformat=3\nid=V2Mod\nName=Initial\ncontrols=ini\nscript_version=2\n\n" +
        "; section separator comment\n" +
        "[RuleToggle]\non=key.press(F6)\ndo=\n    $x = 1\n    $y = 2\n" +
        "[EventHold]\nkey=CTRL+F7\naction=ActionReset\n" +
        "[ActionReset]\ncode=\n    $x = 0\n" +
        "[AnimationWave]\nkey=F8\n");
    var parsed = ModService.ParseIni(File.ReadAllLines(iniPath));
    if (parsed["RuleToggle"]["do"] != "$x = 1\n$y = 2" || parsed["RuleToggle"].ContainsKey("$x"))
        throw new InvalidOperationException("ParseIni did not preserve indented Rule continuation lines.");
    if (parsed["ActionReset"]["code"] != "$x = 0" || parsed["ActionReset"].ContainsKey("$x"))
        throw new InvalidOperationException("ParseIni did not preserve indented Action continuation lines.");

    var mod = ModService.Scan(game).Single();
    var keys = mod.Hotkeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (!keys.Contains("F6  ·  RuleToggle") || !keys.Contains("CTRL+F7  ·  EventHold") || !keys.Contains("F8  ·  AnimationWave"))
        throw new InvalidOperationException("ModService did not extract v2 Rule/Event/Animation hotkeys.");

    ModService.RenameDisplayName(mod, "Renamed V2");
    var updated = File.ReadAllText(iniPath);
    if (updated.IndexOf("Name=Renamed V2", StringComparison.Ordinal) < 0 ||
        updated.IndexOf("name=Renamed V2", StringComparison.Ordinal) >= 0)
        throw new InvalidOperationException("RenameDisplayName duplicated case-variant Name= key.");
    var addedIni = Path.Combine(folder, "no-name.ini");
    File.WriteAllText(addedIni, "[Mod]\nformat=3\nid=NoName\n\n; comment before next\n[PartA]\n");
    var addedText = Encoding.UTF8.GetString(ModService.UpdateIni(File.ReadAllBytes(addedIni),
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Mod"] = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["name"] = "Fresh" }
        }));
    if (addedText.IndexOf("name=Fresh", StringComparison.Ordinal) > addedText.IndexOf("; comment before next", StringComparison.Ordinal))
        throw new InvalidOperationException("UpdateIni inserted new field after trailing blank lines and comments.");
    Console.WriteLine("PASS: v2 INI continuation lines, Rule/Event/Animation hotkeys, case-insensitive rename, and section insertion order.");
}

static void VerifyModRenameTransaction(string fixtureRoot)
{
    var game = Path.Combine(fixtureRoot, "rename-game");
    var modsRoot = ModService.ModsRoot(game);
    var folder = Path.Combine(modsRoot, "LZY");
    Directory.CreateDirectory(folder);
    var ini = Path.Combine(folder, "mod.ini");
    const string originalIni = "; preserve this comment\r\n[Mod]\r\nformat=3\r\nid=stable-lzy\r\nname = Old Name  \r\n\r\n[Other]\r\nname=untouched\r\n";
    var utf8 = new UTF8Encoding(false, true);
    var preamble = new UTF8Encoding(true, true).GetPreamble();
    File.WriteAllBytes(ini, preamble.Concat(utf8.GetBytes(originalIni)).ToArray());
    var opaqueFile = Path.Combine(folder, "untouched.dat");
    var opaqueBytes = new byte[] { 1, 2, 3, 4, 5 };
    File.WriteAllBytes(opaqueFile, opaqueBytes);
    var payload = Path.Combine(folder, "textures", "body.dds");
    Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
    File.WriteAllBytes(payload, new byte[] { 9, 8, 7 });

    var nestedFolder = Path.Combine(folder, "nested");
    Directory.CreateDirectory(nestedFolder);
    File.WriteAllText(Path.Combine(nestedFolder, "mod.ini"), "[Mod]\nid=nested\n");
    var mods = ModService.Scan(game);
    var mod = mods.Single(item => item.Id == "stable-lzy");
    var nested = mods.Single(item => item.Id == "nested");
    ModService.Rename(modsRoot, mod, "Arcane Exotic Dancer", mods);

    var renamedFolder = Path.Combine(modsRoot, "Arcane Exotic Dancer");
    var renamedIni = Path.Combine(renamedFolder, "mod.ini");
    if (Directory.Exists(folder) || !Directory.Exists(renamedFolder) || mod.Folder != renamedFolder || mod.IniPath != renamedIni)
        throw new InvalidOperationException("Mod rename did not move the folder and update the scanned entry paths.");
    if (mod.Name != "Arcane Exotic Dancer" || mod.Id != "stable-lzy")
        throw new InvalidOperationException("Mod rename did not update its name while preserving its stable ID.");
    var expectedIni = originalIni.Replace("name = Old Name  ", "name = Arcane Exotic Dancer  ", StringComparison.Ordinal);
    var renamedBytes = File.ReadAllBytes(renamedIni);
    if (!renamedBytes.AsSpan().StartsWith(preamble) || utf8.GetString(renamedBytes, preamble.Length, renamedBytes.Length - preamble.Length) != expectedIni)
        throw new InvalidOperationException("Mod rename did not preserve the INI encoding, line endings, unrelated sections, or comments.");
    if (!File.ReadAllBytes(Path.Combine(renamedFolder, "untouched.dat")).SequenceEqual(opaqueBytes) ||
        !File.ReadAllBytes(Path.Combine(renamedFolder, "textures", "body.dds")).SequenceEqual(new byte[] { 9, 8, 7 }))
        throw new InvalidOperationException("Mod rename changed or lost files inside the package.");
    if (nested.Folder != Path.Combine(renamedFolder, "nested") || !File.Exists(nested.IniPath))
        throw new InvalidOperationException("Renaming a parent Mod did not update nested Mod paths.");
    if (ModService.Scan(game).Single(item => item.Id == "stable-lzy").Name != "Arcane Exotic Dancer")
        throw new InvalidOperationException("A fresh scan did not read the renamed value from mod.ini.");

    var occupied = Path.Combine(modsRoot, "Occupied");
    var collision = Path.Combine(modsRoot, "collision");
    Directory.CreateDirectory(occupied);
    Directory.CreateDirectory(collision);
    var collisionIni = Path.Combine(collision, "mod.ini");
    const string collisionContents = "[Mod]\nid=collision\n";
    File.WriteAllText(collisionIni, collisionContents);
    var collisionMod = ModService.Scan(game).Single(item => item.Id == "collision");
    var collisionRejected = false;
    try { ModService.Rename(modsRoot, collisionMod, "Occupied", ModService.Scan(game)); }
    catch (IOException) { collisionRejected = true; }
    if (!collisionRejected || !File.Exists(collisionIni) || File.ReadAllText(collisionIni) != collisionContents)
        throw new InvalidOperationException("A folder-name collision changed the Mod INI or moved its source folder.");

    var emptyRejected = false;
    try { ModService.Rename(modsRoot, mod, "  ", ModService.Scan(game)); }
    catch (IOException) { emptyRejected = true; }
    if (!emptyRejected || !Directory.Exists(renamedFolder))
        throw new InvalidOperationException("An empty Mod name was accepted or moved the package.");

    var unnamedFolder = Path.Combine(modsRoot, "unnamed");
    Directory.CreateDirectory(unnamedFolder);
    var unnamedIni = Path.Combine(unnamedFolder, "mod.ini");
    const string unnamedContents = "[Mod]\nformat=3\nid=unnamed\n\n[Other]\nname=other-section\n";
    File.WriteAllText(unnamedIni, unnamedContents);
    var unnamedMod = ModService.Scan(game).Single(item => item.Id == "unnamed");
    ModService.Rename(modsRoot, unnamedMod, "Readable Name", ModService.Scan(game));
    var renamedUnnamedIni = Path.Combine(modsRoot, "Readable Name", "mod.ini");
    if (File.ReadAllText(renamedUnnamedIni) != unnamedContents ||
        ModService.Scan(game).Single(item => item.Id == "unnamed").Name != "Readable Name")
        throw new InvalidOperationException("Renaming a Mod without display-name metadata wrote an unsupported INI key or failed to use the folder name.");

    var titledFolder = Path.Combine(modsRoot, "titled");
    Directory.CreateDirectory(titledFolder);
    File.WriteAllText(Path.Combine(titledFolder, "mod.ini"), "[Mod]\nformat=3\nid=titled\ntitle = Previous Title  \n");
    var titledMod = ModService.Scan(game).Single(item => item.Id == "titled");
    ModService.Rename(modsRoot, titledMod, "Updated Title", ModService.Scan(game));
    if (!File.ReadAllText(Path.Combine(modsRoot, "Updated Title", "mod.ini")).Contains("title = Updated Title  ", StringComparison.Ordinal))
        throw new InvalidOperationException("Renaming a Mod with title metadata did not update the existing display-name field.");
    Console.WriteLine("PASS: Mod rename updates the folder and mod.ini together, preserves package files/IDs, and rejects collisions.");
}

static async Task VerifyManagerUpdateApplyTransaction(string fixtureRoot)
{
    var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
    if (!File.Exists(powershell)) throw new FileNotFoundException("Windows PowerShell is required for the Manager update handoff test.", powershell);

    var fixtureExe = Path.Combine(fixtureRoot, "ManagerUpdateFixture.exe");
    var fixtureSource = Path.Combine(fixtureRoot, "ManagerUpdateFixture.cs");
    await File.WriteAllTextAsync(fixtureSource, """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Threading;
        internal static class ManagerUpdateFixture
        {
            private static void Main()
            {
                var root = AppDomain.CurrentDomain.BaseDirectory;
                File.WriteAllText(Path.Combine(root, "fixture.started"), Process.GetCurrentProcess().Id + "\n" + Environment.CurrentDirectory);
                if (!File.Exists(Path.Combine(root, "fixture.exit-immediately"))) Thread.Sleep(7000);
            }
        }
        """);
    var compile = new ProcessStartInfo(powershell)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        ArgumentList = { "-NoProfile", "-Command", "Add-Type -Path '" + fixtureSource.Replace("'", "''") + "' -OutputAssembly '" + fixtureExe.Replace("'", "''") + "' -OutputType WindowsApplication" }
    };
    await RunHelper(compile, expectSuccess: true);

    await VerifySuccessfulUpdate("manager-update-apply-success", includeSupportFiles: true);
    await VerifySuccessfulUpdate("manager-update-apply-exe-only", includeSupportFiles: false);

    var stage = Path.Combine(fixtureRoot, "manager-update-apply-failure");
    var unpacked = Path.Combine(stage, "unpacked");
    var target = Path.Combine(fixtureRoot, "manager-update-install");
    var cachedPackage = Path.Combine(fixtureRoot, "cached-manager-update.zip");
    await File.WriteAllTextAsync(cachedPackage, "verified package retained after apply failure");
    Directory.CreateDirectory(unpacked);
    Directory.CreateDirectory(target);
    File.Copy(fixtureExe, Path.Combine(unpacked, "EFF.ModManager.exe"));
    File.WriteAllText(Path.Combine(unpacked, "EFF.ModManager.runtimeconfig.json"), "new runtime config");
    File.WriteAllText(Path.Combine(unpacked, "fixture.exit-immediately"), "fail the startup health check");
    Directory.CreateDirectory(Path.Combine(unpacked, "native", "nested"));
    File.WriteAllText(Path.Combine(unpacked, "native", "nested", "decoder.dll"), "new native dependency");
    File.WriteAllText(Path.Combine(target, "EFF.ModManager.exe"), "old executable");
    File.WriteAllText(Path.Combine(target, "EFF.ModManager.runtimeconfig.json"), "old runtime config");
    var script = Path.Combine(stage, "apply-update.ps1");
    await File.WriteAllTextAsync(script,
        ManagerUpdateService.BuildScript(stage, unpacked, target, "EFF.ModManager.exe", 0, showFailureUi: false), new UTF8Encoding(true));
    await RunHelper(new ProcessStartInfo(powershell)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }
    }, expectSuccess: false);

    if (File.ReadAllText(Path.Combine(target, "EFF.ModManager.exe")) != "old executable" ||
        File.ReadAllText(Path.Combine(target, "EFF.ModManager.runtimeconfig.json")) != "old runtime config")
        throw new InvalidOperationException("A failed Manager update did not restore its previous files.");
    var log = Path.Combine(stage, "update.log");
    if (!File.Exists(log) || !File.ReadAllText(log).Contains("Updated Manager exited during startup.", StringComparison.Ordinal) ||
        !File.Exists(Path.Combine(target, "fixture.started")))
        throw new InvalidOperationException("A failed Manager update did not retain its diagnostic log and failed stage.");
    if (File.Exists(Path.Combine(target, "fixture.exit-immediately")) || File.Exists(Path.Combine(target, "native", "nested", "decoder.dll")))
        throw new InvalidOperationException("A failed Manager update retained newly installed support files after rollback.");
    if (!File.Exists(cachedPackage) || File.ReadAllText(cachedPackage) != "verified package retained after apply failure")
        throw new InvalidOperationException("A failed Manager update removed its verified cached package.");
    Console.WriteLine("PASS: failed Manager replacement rolls back files, retains its diagnostic log, and leaves the verified package cached.");

    async Task VerifySuccessfulUpdate(string name, bool includeSupportFiles)
    {
        var successStage = Path.Combine(fixtureRoot, name);
        var successSource = Path.Combine(successStage, "unpacked");
        var successTarget = Path.Combine(fixtureRoot, name + " install 'quoted' 中文");
        Directory.CreateDirectory(successSource);
        Directory.CreateDirectory(successTarget);
        File.Copy(fixtureExe, Path.Combine(successSource, "EFF.ModManager.exe"));
        File.WriteAllText(Path.Combine(successTarget, "EFF.ModManager.exe"), "old executable");
        File.WriteAllText(Path.Combine(successTarget, "preserved.settings"), "keep user configuration");
        if (includeSupportFiles)
        {
            File.WriteAllText(Path.Combine(successSource, "EFF.ModManager.runtimeconfig.json"), "new runtime config");
            File.WriteAllText(Path.Combine(successTarget, "EFF.ModManager.runtimeconfig.json"), "old runtime config");
            Directory.CreateDirectory(Path.Combine(successSource, "native", "nested"));
            File.WriteAllText(Path.Combine(successSource, "native", "nested", "decoder.dll"), "new native dependency");
        }
        var successScript = Path.Combine(successStage, "apply-update.ps1");
        await File.WriteAllTextAsync(successScript,
            ManagerUpdateService.BuildScript(successStage, successSource, successTarget, "EFF.ModManager.exe", 0, showFailureUi: false), new UTF8Encoding(true));
        try
        {
            await RunHelper(new ProcessStartInfo(powershell)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = successStage,
                ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", successScript }
            }, expectSuccess: true);
            if (Directory.Exists(successStage))
                throw new InvalidOperationException("A successful Manager update retained its staging folder. " +
                    (File.Exists(Path.Combine(successStage, "update.log")) ? File.ReadAllText(Path.Combine(successStage, "update.log")) : ""));
            if (!File.ReadAllBytes(Path.Combine(successTarget, "EFF.ModManager.exe")).SequenceEqual(File.ReadAllBytes(fixtureExe)) ||
                File.ReadAllText(Path.Combine(successTarget, "preserved.settings")) != "keep user configuration")
                throw new InvalidOperationException("A successful Manager update lost its executable or unrelated user files.");
            if (includeSupportFiles && (File.ReadAllText(Path.Combine(successTarget, "EFF.ModManager.runtimeconfig.json")) != "new runtime config" ||
                File.ReadAllText(Path.Combine(successTarget, "native", "nested", "decoder.dll")) != "new native dependency"))
                throw new InvalidOperationException("A successful Manager update did not apply its support files and nested dependency.");
            var started = File.ReadAllLines(Path.Combine(successTarget, "fixture.started"));
            if (started.Length != 2 || !string.Equals(started[1], successTarget, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The updated Manager did not start from its installation directory.");
        }
        finally
        {
            var marker = Path.Combine(successTarget, "fixture.started");
            if (File.Exists(marker) && int.TryParse(File.ReadLines(marker).FirstOrDefault(), out var pid))
            {
                try
                {
                    using var launched = Process.GetProcessById(pid);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await launched.WaitForExitAsync(timeout.Token);
                }
                catch (ArgumentException) { }
            }
        }
        Console.WriteLine("PASS: real Windows PowerShell applies and starts a Manager update" + (includeSupportFiles ? " with support files and nested dependencies." : " containing only the executable."));
    }

    static async Task RunHelper(ProcessStartInfo start, bool expectSuccess)
    {
        using var process = Process.Start(start) ?? throw new IOException("Could not start the isolated Manager update transaction test.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        var output = await standardOutput + await standardError;
        if ((process.ExitCode == 0) != expectSuccess)
        {
            var log = Path.Combine(start.WorkingDirectory, "update.log");
            throw new InvalidOperationException("Manager update helper returned " + process.ExitCode + ". " + output + (File.Exists(log) ? File.ReadAllText(log) : ""));
        }
        if (output.Length > 0) Console.WriteLine("Manager update helper output: " + output);
    }
}

static void VerifyCompiledModCacheMigration(string fixtureRoot)
{
    var mod = Path.Combine(fixtureRoot, "legacy-repair-mod");
    Directory.CreateDirectory(Path.Combine(mod, "compiled.blocks"));
    Directory.CreateDirectory(Path.Combine(mod, "meshes"));
    File.WriteAllText(Path.Combine(mod, "mod.ini"), "[Mod]\nid=Legacy\n");
    File.WriteAllText(Path.Combine(mod, "meshes", "petal.mesh"), "author mesh");
    if (CompiledModCache.Detect(mod) != CompiledModCacheKind.Missing)
        throw new InvalidOperationException("A package without a compiled cache was not recognized as a cold build.");
    File.WriteAllBytes(Path.Combine(mod, "compiled.bin"), System.Text.Encoding.ASCII.GetBytes("EFF_MOD_BLOCKS/1"));
    File.WriteAllText(Path.Combine(mod, "compiled.blocks", new string('A', 64) + ".bin"), "old generated block");
    File.WriteAllText(Path.Combine(mod, "source-inputs.bin"), "old source routes");

    if (CompiledModCache.Detect(mod) != CompiledModCacheKind.LegacyOrUnknown)
        throw new InvalidOperationException("An EFF_MOD_BLOCKS/1 package was treated as a reusable current cache.");
    CompiledModCache.ClearDerived(mod);
    if (File.Exists(Path.Combine(mod, "compiled.bin")) || File.Exists(Path.Combine(mod, "source-inputs.bin")) || Directory.Exists(Path.Combine(mod, "compiled.blocks")) ||
        !File.Exists(Path.Combine(mod, "mod.ini")) || !File.Exists(Path.Combine(mod, "meshes", "petal.mesh")))
        throw new InvalidOperationException("Cold migration cleanup did not remove only generated package data.");

    File.WriteAllBytes(Path.Combine(mod, "compiled.bin"), System.Text.Encoding.ASCII.GetBytes("EFF_MOD_BLOCKS/2"));
    if (CompiledModCache.Detect(mod) != CompiledModCacheKind.CurrentBlockStore)
        throw new InvalidOperationException("The current EFF_MOD_BLOCKS/2 cache was not recognized.");
    Console.WriteLine("PASS: old compiled caches are selected for author-driven cold migration while current block stores remain reusable.");
}
static void VerifyExternalDllVersionDetection(string fixtureRoot)
{
    var game = Path.Combine(fixtureRoot, "external-dll-game");
    var plugin = Path.Combine(game, "plugin");
    Directory.CreateDirectory(plugin);
    var source = typeof(GameDiscovery).Assembly.Location;
    var dll = Path.Combine(plugin, "eff.dll");
    File.Copy(source, dll);
    var metadata = FileVersionInfo.GetVersionInfo(source);
    var rawVersion = metadata.ProductVersion;
    if (!Version.TryParse(rawVersion?.Split('+', '-', ' ')[0], out var parsed))
        throw new InvalidOperationException("The test assembly has no parseable product version.");
    var expected = new Version(parsed.Major, Math.Max(parsed.Minor, 0), Math.Max(parsed.Build, 0));
    var installed = DllInstallService.InstalledVersion(game);
    if (installed != expected)
        throw new InvalidOperationException("An externally installed DLL version was not detected from file metadata.");

    var settings = new AppSettings { IgnoredManagerVersion = "0.1.1", IgnoredDllVersion = "1.9.0" };
    var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
    if (restored.IgnoredManagerVersion != settings.IgnoredManagerVersion || restored.IgnoredDllVersion != settings.IgnoredDllVersion)
        throw new InvalidOperationException("Ignored update versions did not survive settings serialization.");
    Console.WriteLine("PASS: external DLL version detection and ignored-update settings persistence.");
}

static void VerifyUnpackedWorkspaceLookup(string fixtureRoot)
{
    var previousLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    var previousRoot = Environment.GetEnvironmentVariable("EFF_RESOURCE_ROOT");
    var unpackedWorkspace = Path.Combine(fixtureRoot, "unpacked-workspace");
    var resourceRoot = Path.Combine(fixtureRoot, "shared-tools");
    var game = Path.Combine(fixtureRoot, "game");
    var indexDirectory = Path.Combine(unpackedWorkspace, "index");
    Directory.CreateDirectory(indexDirectory);
    File.WriteAllText(Path.Combine(indexDirectory, "endfield_assets.eidx"), "test index");
    File.WriteAllText(Path.Combine(indexDirectory, "endfield-index-manifest.json"), "{}");
    Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(fixtureRoot, "local-app-data"));
    Environment.SetEnvironmentVariable("EFF_RESOURCE_ROOT", null);
    try
    {
        SharedResources.SetResourceRoot(resourceRoot);
        SharedResources.SetIndexWorkspace(unpackedWorkspace);
        var registryPath = Path.Combine(SharedResources.MetadataRoot, "registry.json");
        File.WriteAllText(registryPath, JsonSerializer.Serialize(new
        {
            format = "EFF_SHARED_INDEXES/1",
            entries = new[] { new { game, workspace = unpackedWorkspace } }
        }));

        var selected = EndfieldSharedIndexes.WorkspacePath(SharedResources.IndexWorkspace);
        if (!string.Equals(selected, unpackedWorkspace, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The user-selected AnimeStudio index workspace was not read from shared settings.");
        if (!EndfieldSharedIndexes.Workspaces(game).Contains(unpackedWorkspace, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The index workspace registered by AnimeStudio was not discovered by Mod Manager.");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocal);
        Environment.SetEnvironmentVariable("EFF_RESOURCE_ROOT", previousRoot);
    }
    Console.WriteLine("PASS: the shared index setting and AnimeStudio game registration are discovered independently of the tools root.");
}

static void VerifySharedResourceSettings(string fixtureRoot)
{
    var previousLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    var previousRoot = Environment.GetEnvironmentVariable("EFF_RESOURCE_ROOT");
    var local = Path.Combine(fixtureRoot, "local-app-data");
    var resourceRoot = Path.Combine(fixtureRoot, "selected-resource-root");
    var workspace = Path.Combine(fixtureRoot, "animestudio-workspace");
    try
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", local);
        Environment.SetEnvironmentVariable("EFF_RESOURCE_ROOT", null);
        SharedResources.SetResourceRoot(resourceRoot);
        if (Environment.GetEnvironmentVariable("EFF_RESOURCE_ROOT") is not null)
            throw new InvalidOperationException("Selecting a shared resource root must not pin a process-local override.");
        var animeStudioExe = Path.Combine(fixtureRoot, "AnimeStudio", "AnimeStudio.GUI.exe");
        File.WriteAllText(SharedResources.SettingsPath, JsonSerializer.Serialize(new
        {
            format = "EFF_SHARED_RESOURCES/1",
            resourceRoot,
            indexWorkspace = "",
            animeStudio = animeStudioExe
        }));
        SharedResources.SetIndexWorkspace(workspace);
        if (JsonDocument.Parse(File.ReadAllText(SharedResources.SettingsPath)).RootElement.GetProperty("animeStudio").GetString() != animeStudioExe)
            throw new InvalidOperationException("SetIndexWorkspace overwrote animeStudio.");
        var stored = JsonDocument.Parse(File.ReadAllText(SharedResources.SettingsPath)).RootElement;
        if (stored.GetProperty("resourceRoot").GetString() != resourceRoot ||
            stored.GetProperty("indexWorkspace").GetString() != workspace)
            throw new InvalidOperationException("Shared path settings did not preserve both the tools root and AnimeStudio index workspace.");

        SharedResources.SetResourceRoot(Path.Combine(fixtureRoot, "updated-resource-root"));
        if (JsonDocument.Parse(File.ReadAllText(SharedResources.SettingsPath)).RootElement.GetProperty("animeStudio").GetString() != animeStudioExe)
            throw new InvalidOperationException("Changing the tools root overwrote the registered AnimeStudio path.");
        if (SharedResources.ResourceRoot != Path.GetFullPath(Path.Combine(fixtureRoot, "updated-resource-root")))
            throw new InvalidOperationException("A resource root changed by another client was not re-read from shared settings.");
        if (SharedResources.IndexWorkspace != workspace)
            throw new InvalidOperationException("Changing the tools root overwrote the registered AnimeStudio workspace.");

        var digest = new string('a', 64);
        var package = Path.Combine(SharedResources.ResourceRoot, "tools", digest);
        var native = Path.Combine(package, "nativepack");
        Directory.CreateDirectory(native);
        Directory.CreateDirectory(Path.Combine(package, "vendor", "PIL"));
        foreach (var name in new[] { "eff_resource_pack.exe", "eff_author_assets.dll", "eff_source_index.exe", "eff_author_core.dll", "package-protocol.json", "texconv.exe", "eff_migrate_mods.exe", "THIRD_PARTY_NOTICES" })
            File.WriteAllText(Path.Combine(native, name), "fixture");
        var sourceExporter = Path.Combine(native, "source-exporter");
        Directory.CreateDirectory(sourceExporter);
        foreach (var name in new[] { "eff_migrate_sources.exe", "AnimeStudio.GUI.dll", "AnimeStudio.GUI.deps.json", "AnimeStudio.GUI.runtimeconfig.json" })
            File.WriteAllText(Path.Combine(sourceExporter, name), "fixture");
        File.WriteAllText(Path.Combine(package, "vendor", "PIL", "__init__.py"), "");
        File.WriteAllBytes(Path.Combine(package, "vendor", "PIL", "_imaging.cp311-win_amd64.pyd"), []);
        File.WriteAllBytes(Path.Combine(package, "vendor", "PIL", "_imaging.cp313-win_amd64.pyd"), []);
        File.WriteAllText(Path.Combine(SharedResources.ResourceRoot, "tools", "current.json"), JsonSerializer.Serialize(new
        {
            format = "EFF_SHARED_NATIVE_TOOLS_INSTALL/3",
            sha256 = digest,
            release = "fixture"
        }));
        if (SharedNativeTools.FindInstalledCompiler(SharedResources.ResourceRoot) != Path.Combine(native, "eff_resource_pack.exe"))
            throw new InvalidOperationException("Mod Manager did not discover the shared package prepared by another client.");

        var migrationDigest = new string('b', 64);
        var migrationNative = Path.Combine(SharedResources.ResourceRoot, "tools", migrationDigest, "nativepack");
        var migrationExporter = Path.Combine(migrationNative, "source-exporter");
        var migrationPil = Path.Combine(SharedResources.ResourceRoot, "tools", migrationDigest, "vendor", "PIL");
        Directory.CreateDirectory(migrationNative);
        Directory.CreateDirectory(migrationExporter);
        Directory.CreateDirectory(migrationPil);
        foreach (var name in new[] { "eff_author_assets.dll", "eff_author_core.dll", "texconv.exe", "eff_migrate_mods.exe", "THIRD_PARTY_NOTICES" })
            File.WriteAllText(Path.Combine(migrationNative, name), "fixture");
        foreach (var name in new[] { "eff_migrate_sources.exe", "AnimeStudio.GUI.dll", "AnimeStudio.GUI.deps.json", "AnimeStudio.GUI.runtimeconfig.json" })
            File.WriteAllText(Path.Combine(migrationExporter, name), "fixture");
        File.WriteAllText(Path.Combine(migrationPil, "__init__.py"), "");
        File.WriteAllBytes(Path.Combine(migrationPil, "_imaging.cp311-win_amd64.pyd"), []);
        File.WriteAllBytes(Path.Combine(migrationPil, "_imaging.cp313-win_amd64.pyd"), []);
        File.WriteAllText(Path.Combine(SharedResources.ResourceRoot, "tools", "legacy-migration.json"), JsonSerializer.Serialize(new
        {
            format = "EFF_LEGACY_MIGRATOR_INSTALL/1",
            sha256 = migrationDigest,
            release = "fixture"
        }));
        if (LegacyMigrationTools.FindInstalledMigrator(SharedResources.ResourceRoot) != Path.Combine(native, "eff_migrate_mods.exe"))
            throw new InvalidOperationException("Mod Manager did not reuse the migration tool from the shared Format 3 package.");
        File.WriteAllText(Path.Combine(SharedResources.ResourceRoot, "tools", "current.json"), JsonSerializer.Serialize(new
        {
            format = "EFF_SHARED_NATIVE_TOOLS_INSTALL/2",
            sha256 = digest,
            release = "older-client"
        }));
        if (LegacyMigrationTools.FindInstalledMigrator(SharedResources.ResourceRoot) != Path.Combine(migrationNative, "eff_migrate_mods.exe"))
            throw new InvalidOperationException("Mod Manager did not retain the standalone migration cache alongside an older shared-tools receipt.");

        var index = Path.Combine(workspace, "index", "endfield_assets.eidx");
        Directory.CreateDirectory(Path.GetDirectoryName(index)!);
        File.WriteAllText(index, "index");
        if (EndfieldSharedIndexes.WorkspacePath(index) != workspace ||
            EndfieldSharedIndexes.WorkspacePath(Path.GetDirectoryName(index)!) != workspace)
            throw new InvalidOperationException("An index file or index directory did not resolve to its AnimeStudio workspace.");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LOCALAPPDATA", previousLocal);
        Environment.SetEnvironmentVariable("EFF_RESOURCE_ROOT", previousRoot);
    }
    Console.WriteLine("PASS: the selected tools root, AnimeStudio index workspace, and cross-client shared-tool cache are recognized together.");
}

static void VerifyLegacyMigrationBatch(string fixtureRoot)
{
    var root = Path.Combine(fixtureRoot, "legacy-migration-batch");
    var backup = Path.Combine(root, "plugin", "backup");
    var mods = Path.Combine(root, "plugin", "mods");
    var stage = Path.Combine(mods, ".effmm-migration-test");
    var original = Path.Combine(backup, "Alpha");
    var staged = Path.Combine(stage, "Alpha");
    Directory.CreateDirectory(original);
    Directory.CreateDirectory(staged);
    File.WriteAllText(Path.Combine(original, "mod.ini"), "[Mod]\nformat=2\nid=Alpha\nname=Alpha source\n");
    File.WriteAllText(Path.Combine(original, "author.txt"), "preserved");
    File.WriteAllText(Path.Combine(staged, "mod.ini"), "[Mod]\nformat=3\nid=Alpha\nname=Alpha migrated\n");

    var sources = LegacyMigrationService.InspectBackup(backup);
    if (sources.Count != 1 || sources[0].Id != "Alpha")
        throw new InvalidOperationException("Format 2 backup discovery did not return the expected Mod.");
    LegacyMigrationService.PublishBatch(mods, stage, sources);
    var installedBackupMigration = ModService.ScanTree(Path.Combine(mods, "Alpha")).Single();
    var preservedBackupMigration = ModService.ScanTree(original).Single();
    if (!File.Exists(Path.Combine(mods, "Alpha", "mod.ini")) ||
        !File.Exists(Path.Combine(original, "author.txt")) ||
        File.ReadAllText(Path.Combine(original, "author.txt")) != "preserved" ||
        installedBackupMigration.Format != "3" || preservedBackupMigration.Format != "2")
        throw new InvalidOperationException("Publishing did not retain the source backup while installing the migrated output.");

    var conflictBackup = Path.Combine(root, "conflict-backup");
    var conflictStage = Path.Combine(mods, ".effmm-migration-conflict");
    var conflictSource = Path.Combine(conflictBackup, "Alpha");
    Directory.CreateDirectory(conflictSource);
    Directory.CreateDirectory(Path.Combine(conflictStage, "Alpha"));
    File.WriteAllText(Path.Combine(conflictSource, "mod.ini"), "[Mod]\nformat=2\nid=Alpha\n");
    File.WriteAllText(Path.Combine(conflictStage, "Alpha", "mod.ini"), "[Mod]\nformat=3\nid=Alpha\n");
    var conflictSources = LegacyMigrationService.InspectBackup(conflictBackup);
    var originalBytes = File.ReadAllBytes(Path.Combine(mods, "Alpha", "mod.ini"));
    LegacyMigrationService.PublishBatch(mods, conflictStage, conflictSources);
    if (!File.Exists(Path.Combine(mods, "Alpha 2", "mod.ini")) ||
        !originalBytes.SequenceEqual(File.ReadAllBytes(Path.Combine(mods, "Alpha", "mod.ini"))) ||
        !File.Exists(Path.Combine(conflictSource, "mod.ini")))
        throw new InvalidOperationException("Migrating another author copy did not allocate a unique installation and preserve the existing Mod and backup.");

    var repeatedBackup = Path.Combine(root, "same-author-backup");
    var repeatedStage = Path.Combine(mods, ".effmm-same-author-stage");
    foreach (var name in new[] { "TargetA", "TargetB" })
    {
        Directory.CreateDirectory(Path.Combine(repeatedBackup, name));
        Directory.CreateDirectory(Path.Combine(repeatedStage, name));
        File.WriteAllText(Path.Combine(repeatedBackup, name, "mod.ini"), "[Mod]\nformat=2\nid=SharedWeapon\nname=" + name + "\n");
        File.WriteAllText(Path.Combine(repeatedStage, name, "mod.ini"), "[Mod]\nformat=3\nid=SharedWeapon\nname=" + name + "\n");
        File.WriteAllText(Path.Combine(repeatedStage, name, "author.dat"), name);
    }
    var repeatedSources = LegacyMigrationService.InspectBackup(repeatedBackup);
    if (repeatedSources.Count != 2 || repeatedSources.Any(item => item.Id != "SharedWeapon"))
        throw new InvalidOperationException("A backup containing same-ID installations was rejected or deduplicated by author ID.");
    LegacyMigrationService.PublishBatch(mods, repeatedStage, repeatedSources);
    var repeatedInstalled = ModService.ScanTree(mods).Where(item => item.Id == "SharedWeapon").ToArray();
    if (repeatedInstalled.Length != 2 || repeatedInstalled.Any(item => item.Format != "3") ||
        repeatedInstalled.Select(item => File.ReadAllText(Path.Combine(item.Folder, "author.dat")))
            .Distinct(StringComparer.Ordinal).Count() != 2 ||
        ModService.ScanTree(repeatedBackup).Count(item => item.Format == "2") != 2)
        throw new InvalidOperationException("A same-ID migration batch mixed installations or changed the original backups.");

    var installedLegacy = Path.Combine(mods, "Gamma");
    var replacementStage = Path.Combine(mods, ".effmm-replacement-stage");
    var replacementKey = "gamma-source";
    var replacement = Path.Combine(replacementStage, replacementKey);
    Directory.CreateDirectory(installedLegacy);
    Directory.CreateDirectory(replacement);
    File.WriteAllText(Path.Combine(installedLegacy, "mod.ini"), "[Mod]\nformat=2\nid=Gamma\n");
    File.WriteAllText(Path.Combine(installedLegacy, "legacy.dat"), "rollback copy");
    File.WriteAllText(Path.Combine(replacement, "mod.ini"), "[Mod]\nformat=3\nid=Gamma\n");
    LegacyMigrationService.PublishReplacements(mods, replacementStage,
        [new LegacyModSource(replacementKey, "Gamma", "Gamma")],
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [replacementKey] = installedLegacy },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    var replaced = ModService.ScanTree(installedLegacy).Single();
    var rollbackFile = Directory.EnumerateFiles(
        Path.Combine(mods, ".eff-repair-backups", "format2-migration"), "legacy.dat", SearchOption.AllDirectories).Single();
    var rollbackMod = ModService.ScanTree(Path.GetDirectoryName(rollbackFile)!).Single();
    var activeMods = ModService.Scan(root);
    if (replaced.Format != "3" || rollbackMod.Format != "2" ||
        activeMods.Any(mod => mod.Format != "3") ||
        File.ReadAllText(rollbackFile) != "rollback copy")
        throw new InvalidOperationException("Repair migration did not publish Format 3 while preserving the old Format 2 folder.");

    var rollbackStage = Path.Combine(mods, ".effmm-rollback-stage");
    var rollbackOriginal = Path.Combine(mods, "RollbackA");
    Directory.CreateDirectory(rollbackOriginal);
    var rollbackIni = "[Mod]\nformat=2\nid=SharedRollback\n";
    File.WriteAllText(Path.Combine(rollbackOriginal, "mod.ini"), rollbackIni);
    File.WriteAllText(Path.Combine(rollbackOriginal, "original.dat"), "keep this original");
    var rollbackSources = new[]
    {
        new LegacyModSource("RollbackA", "SharedRollback", "RollbackA"),
        new LegacyModSource("RollbackB", "SharedRollback", "RollbackB")
    };
    foreach (var source in rollbackSources)
    {
        Directory.CreateDirectory(Path.Combine(rollbackStage, source.FolderName));
        File.WriteAllText(Path.Combine(rollbackStage, source.FolderName, "mod.ini"), "[Mod]\nformat=3\nid=SharedRollback\n");
    }
    var rollbackRejected = false;
    try
    {
        LegacyMigrationService.PublishReplacements(mods, rollbackStage, rollbackSources,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["RollbackA"] = rollbackOriginal,
                ["RollbackB"] = Path.Combine(mods, "missing-selected-installation")
            }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
    catch (IOException error) when (error.Message.Contains("Original Mods were restored", StringComparison.Ordinal))
    { rollbackRejected = true; }
    if (!rollbackRejected || File.ReadAllText(Path.Combine(rollbackOriginal, "mod.ini")) != rollbackIni ||
        File.ReadAllText(Path.Combine(rollbackOriginal, "original.dat")) != "keep this original" ||
        rollbackSources.Any(source => !File.Exists(Path.Combine(rollbackStage, source.FolderName, "mod.ini"))))
        throw new InvalidOperationException("A failed same-ID replacement batch did not restore its earlier installation and retain staged outputs.");

    Console.WriteLine("PASS: legacy migration validates Format 2 inputs, publishes independent author copies, and preserves originals and backups.");
}

static void VerifyFormat2RepairRequiresMigration(string fixtureRoot)
{
    var oldMod = Path.Combine(fixtureRoot, "format2-repair-guard");
    Directory.CreateDirectory(oldMod);
    File.WriteAllText(Path.Combine(oldMod, "mod.ini"), "[Mod]\nformat=2\nid=Legacy\n");
    var rejected = false;
    try { ModService.RequireFormat3(oldMod); }
    catch (IOException error) when (error.Message.Contains("Migrate it to Format 3", StringComparison.Ordinal)) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("The cache repair path accepted a Format 2 Mod without migrating it.");
    File.WriteAllText(Path.Combine(oldMod, "mod.ini"), "[Mod]\nformat=3\nid=Legacy\n");
    ModService.RequireFormat3(oldMod);
    File.WriteAllText(Path.Combine(oldMod, "mod.ini"), "[Mod]\nformat=4\nid=Future\n");
    rejected = false;
    try { ModService.RequireFormat3(oldMod); }
    catch (IOException error) when (error.Message.Contains("Only Format 3 Mods", StringComparison.Ordinal)) { rejected = true; }
    if (!rejected) throw new InvalidOperationException("An unknown Mod format was routed into Format 3 cache repair.");
    Console.WriteLine("PASS: cache repair rejects Format 2 and only accepts Format 3 after migration.");
}

static void VerifyLegacyEffectPrefabParsing()
{
    var prefabs = LegacyMigrationService.ParseEffectPrefabs("""
        {"effects":[{"mod":"Alpha","prefab":"actors/fx/strike.prefab"},{"mod":"Beta","prefab":"actors\\fx\\strike.prefab"},{"mod":"Beta","prefab":"actors/fx/spark.prefab"}]}
        """);
    if (!prefabs.SequenceEqual(new[] { "actors/fx/spark.prefab", "actors/fx/strike.prefab" }))
        throw new InvalidOperationException("Legacy effect Prefabs were not normalized, deduplicated, and sorted.");

    foreach (var json in new[]
    {
        "{}",
        "{\"effects\":[{\"prefab\":\"../outside.prefab\"}]}",
        "{\"effects\":[{\"prefab\":\"C:/outside.prefab\"}]}",
        "{\"effects\":[{\"prefab\":\"actors/fx/not-an-effect.txt\"}]}",
    })
    {
        var rejected = false;
        try { LegacyMigrationService.ParseEffectPrefabs(json); }
        catch (InvalidDataException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("An invalid legacy effect Prefab response was accepted.");
    }
    Console.WriteLine("PASS: legacy effect Prefabs are deduplicated and unsafe or malformed paths are rejected.");
}

static async Task VerifyLegacyMigrationDownloadsPublicIndexAsync(string fixtureRoot)
{
    var game = Path.Combine(fixtureRoot, "migration-public-index-game");
    var resourceRoot = Path.Combine(fixtureRoot, "migration-public-index-resources");
    var content = "EFF_BUNDLE_CONTENT/1:" + new string('F', 64);
    EndfieldVfsArchive.CurrentContentIdentity = content;
    EndfieldSharedIndexes.CurrentWorkspace = null;
    EndfieldSharedIndexes.RememberedWorkspace = null;
    var payload = System.Text.Encoding.UTF8.GetBytes("verified-public-index-package");
    var packageHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
    const string catalogSource = "https://api.github.com/repos/ssice-a/EFF/releases?per_page=100";
    const string catalogUrl = "https://github.com/ssice-a/EFF/releases/download/v9.0.0/eff-index-catalog.json";
    const string packageUrl = "https://github.com/ssice-a/EFF/releases/download/v9.0.0/index.effindex.gz";
    var index = new IndexDownload(new EndfieldIndexRelease("EFF_INDEX_RELEASE/1", "20261101", content,
        "index.effindex.gz", payload.Length, packageHash, 128, new string('A', 64)), packageUrl);
    var catalog = new RepairCatalog("EFF_REPAIR_CATALOG/1", "0.4.0", "", [index]);
    var releases = JsonSerializer.Serialize(new[]
    {
        new { assets = new[] { new { name = "eff-index-catalog.json", browser_download_url = catalogUrl } } }
    });
    var routes = new Dictionary<string, Func<HttpResponseMessage>>(StringComparer.OrdinalIgnoreCase)
    {
        [catalogSource] = () => Response(releases),
        [catalogUrl] = () => Response(JsonSerializer.Serialize(catalog)),
        [packageUrl] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }
    };
    using var client = new HttpClient(new HttpRouteHandler(routes));
    var oldSource = Environment.GetEnvironmentVariable("EFF_INDEX_CATALOG");
    Environment.SetEnvironmentVariable("EFF_INDEX_CATALOG", catalogSource);
    try
    {
        var workspace = await LegacyMigrationService.ResolveWorkspaceAsync(game, "", resourceRoot, null,
            CancellationToken.None, client);
        var indexPath = Path.Combine(workspace, "index", "endfield_assets.eidx");
        var packagePath = EndfieldIndexUpdates.CachedPackage(index, resourceRoot);
        if (!File.Exists(indexPath) || !File.Exists(indexPath + ".bundles") || !File.Exists(packagePath) ||
            !packagePath.StartsWith(Path.GetFullPath(resourceRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            EndfieldSharedIndexes.RememberedWorkspace != workspace)
            throw new InvalidOperationException("Migration did not download, import, and register the matching public index.");

        EndfieldVfsArchive.CurrentContentIdentity = "EFF_BUNDLE_CONTENT/1:" + new string('0', 64);
        var mismatchedResources = Path.Combine(fixtureRoot, "migration-mismatched-public-index-resources");
        var rejected = false;
        try
        {
            await LegacyMigrationService.ResolveWorkspaceAsync(game, "", mismatchedResources, null,
                CancellationToken.None, client);
        }
        catch (IOException) { rejected = true; }
        if (!rejected || Directory.Exists(mismatchedResources))
            throw new InvalidOperationException("Migration accepted or downloaded an index for different game contents.");
        Console.WriteLine("PASS: migration downloads and imports the exact public index when no local workspace is available.");
    }
    finally { Environment.SetEnvironmentVariable("EFF_INDEX_CATALOG", oldSource); }
}

static void VerifyLegacyMigrationToolExtraction(string fixtureRoot)
{
    var root = Path.Combine(fixtureRoot, "legacy-migration-tools");
    var archivePath = Path.Combine(root, "tools.zip");
    var resourceRoot = Path.Combine(root, "resources");
    var destination = Path.Combine(resourceRoot, "tools", new string('c', 64));
    Directory.CreateDirectory(root);
    using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
    {
        static void Add(ZipArchive archive, string path, string data)
        {
            using var writer = new StreamWriter(archive.CreateEntry(path).Open());
            writer.Write(data);
        }
        foreach (var name in new[] { "eff_author_assets.dll", "eff_author_core.dll", "texconv.exe", "eff_migrate_mods.exe", "THIRD_PARTY_NOTICES" })
            Add(archive, "EFF_Native_Tools/nativepack/" + name, "tool");
        foreach (var name in new[] { "eff_migrate_sources.exe", "AnimeStudio.GUI.dll", "AnimeStudio.GUI.deps.json", "AnimeStudio.GUI.runtimeconfig.json" })
            Add(archive, "EFF_Native_Tools/nativepack/source-exporter/" + name, "source exporter");
        Add(archive, "EFF_Native_Tools/vendor/PIL/__init__.py", "");
        Add(archive, "EFF_Native_Tools/vendor/PIL/_imaging.cp311-win_amd64.pyd", "cp311");
        Add(archive, "EFF_Native_Tools/vendor/PIL/_imaging.cp313-win_amd64.pyd", "cp313");
        Add(archive, "EFF_Native_Tools/vendor/PIL/Image.py", "shared image module");
    }

    LegacyMigrationTools.Extract(archivePath, destination, resourceRoot);
    if (!File.Exists(Path.Combine(destination, "vendor", "PIL", "Image.py")) ||
        !File.Exists(Path.Combine(destination, "nativepack", "eff_migrate_mods.exe")) ||
        !File.Exists(Path.Combine(destination, "nativepack", "source-exporter", "eff_migrate_sources.exe")))
        throw new InvalidOperationException("The migration tool installer dropped files required by Pillow or the Format 3 migrator.");

    Console.WriteLine("PASS: migration tool extraction retains the complete shared Pillow package and validates the migrator payload.");
}

static async Task VerifyHistoricalIndexLookupAsync()
{
    static IndexDownload Index(string version, char hash)
    {
        var content = "EFF_BUNDLE_CONTENT/1:" + new string(hash, 64);
        return new(new EndfieldIndexRelease("EFF_INDEX_RELEASE/1", version, content, version + ".effindex.gz",
            10, new string('A', 64), 100, new string('B', 64)), "https://github.com/ssice-a/EFF/releases/download/test/index.gz");
    }

    var current = Index("20261022", 'C');
    var historical = Index("20261017", 'F');
    var latestCatalog = new RepairCatalog("EFF_REPAIR_CATALOG/1", "0.3.0", "", [current]);
    var historicalCatalog = new RepairCatalog("EFF_REPAIR_CATALOG/1", "0.2.0", "", [historical]);
    const string source = "https://api.github.com/repos/ssice-a/EFF/releases?per_page=100";
    const string nextPage = "https://api.github.com/repos/ssice-a/EFF/releases?per_page=100&page=2";
    const string latestCatalogUrl = "https://github.com/ssice-a/EFF/releases/download/v1.9.0/eff-index-catalog.json";
    const string historicalCatalogUrl = "https://github.com/ssice-a/EFF/releases/download/v1.8.1/eff-index-catalog.json";
    var releases = JsonSerializer.Serialize(new[]
    {
        new { assets = new[] { new { name = "eff-index-catalog.json", browser_download_url = latestCatalogUrl } } }
    });
    var olderReleases = JsonSerializer.Serialize(new[]
    {
        new { assets = new[] { new { name = "eff-index-catalog.json", browser_download_url = historicalCatalogUrl } } }
    });
    var routes = new Dictionary<string, Func<HttpResponseMessage>>(StringComparer.OrdinalIgnoreCase)
    {
        [source] = () => Response(releases, "<" + nextPage + ">; rel=\"next\""),
        [nextPage] = () => Response(olderReleases),
        [latestCatalogUrl] = () => Response(JsonSerializer.Serialize(latestCatalog)),
        [historicalCatalogUrl] = () => Response(JsonSerializer.Serialize(historicalCatalog))
    };
    using var client = new HttpClient(new HttpRouteHandler(routes));
    var match = await EndfieldIndexUpdates.Find(source, historical.Release.GameContent, CancellationToken.None, client);
    if (match != historical) throw new InvalidOperationException("An index from an older EFF Release was not selected.");
    var missing = await EndfieldIndexUpdates.Find(source, "EFF_BUNDLE_CONTENT/1:" + new string('0', 64), CancellationToken.None, client);
    if (missing != current)
        throw new InvalidOperationException("The newest published index was not selected when there was no exact content match.");
    var publishedRows = new[] { new BundleContentInfo("a.ab", new string('A', 32), 10), new BundleContentInfo("b.ab", new string('B', 32), 20) };
    var installedRows = new[] { new BundleContentInfo("A.ab", new string('C', 32), 11), new BundleContentInfo("b.ab", new string('D', 32), 21) };
    if (!RepairCatalogLookup.BundlePathsCompatible(publishedRows, installedRows))
        throw new InvalidOperationException("Bundle content metadata differences blocked an otherwise compatible path set.");
    if (RepairCatalogLookup.BundlePathsCompatible(publishedRows, [installedRows[0], new BundleContentInfo("c.ab", new string('D', 32), 21)]))
        throw new InvalidOperationException("A different Bundle path set was accepted.");
    Console.WriteLine("PASS: historical exact match, latest-index fallback, and Bundle-path compatibility.");
}

static HttpResponseMessage Response(string json, string? link = null)
{
    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    if (link != null) response.Headers.Add("Link", link);
    return response;
}

static void Equal(string expected, string actual, string label)
{
    if (!string.Equals(expected, actual, StringComparison.Ordinal)) throw new InvalidOperationException(label + ": expected '" + expected + "', got '" + actual + "'.");
}
static void CreateZip(string path, params (string Name, string Text)[] entries)
{
    using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var (name, text) in entries)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }
}

static async Task VerifyOfficialDllInstallAsync(string fixtureRoot)
{
    var gameRoot = Path.Combine(fixtureRoot, "fake-game");
    var pluginRoot = Path.Combine(gameRoot, "plugin");
    Directory.CreateDirectory(Path.Combine(gameRoot, "Endfield_Data"));
    Directory.CreateDirectory(pluginRoot);
    File.WriteAllText(Path.Combine(gameRoot, "Endfield.exe"), "game");
    File.WriteAllText(Path.Combine(gameRoot, "GameAssembly.dll"), "assembly");
    File.WriteAllText(Path.Combine(pluginRoot, "eff.dll"), "original dll");
    File.WriteAllText(Path.Combine(pluginRoot, "eff.ini"), "user configuration");
    File.WriteAllText(Path.Combine(pluginRoot, "package-protocol.json"), "original protocol");
    File.WriteAllText(Path.Combine(gameRoot, "d3dcompiler_47.dll"), "original proxy");

    var version = await DllInstallService.InstallOrUpdateAsync(gameRoot, null, CancellationToken.None);
    if (version < new Version(1, 9, 0)) throw new InvalidOperationException("Unexpected EFF DLL version: " + version);
    if (File.ReadAllText(Path.Combine(pluginRoot, "eff.ini")) != "user configuration") throw new InvalidOperationException("User configuration was overwritten.");
    if (File.ReadAllText(Path.Combine(pluginRoot, "eff.dll")) == "original dll") throw new InvalidOperationException("EFF DLL was not installed.");
    if (!DllInstallService.IsManaged(gameRoot)) throw new InvalidOperationException("Install manifest was not written.");

    File.WriteAllText(Path.Combine(pluginRoot, "eff.dll"), "external replacement");
    File.Delete(Path.Combine(pluginRoot, "package-protocol.json"));
    var outcome = DllInstallService.Uninstall(gameRoot);
    if (File.ReadAllText(Path.Combine(pluginRoot, "eff.dll")) != "external replacement") throw new InvalidOperationException("Uninstall removed a file modified externally.");
    if (File.ReadAllText(Path.Combine(pluginRoot, "package-protocol.json")) != "original protocol") throw new InvalidOperationException("Original protocol file was not restored.");
    if (File.ReadAllText(Path.Combine(gameRoot, "d3dcompiler_47.dll")) != "original proxy") throw new InvalidOperationException("Original root proxy was not restored.");
    if (File.ReadAllText(Path.Combine(pluginRoot, "eff.ini")) != "user configuration") throw new InvalidOperationException("User configuration changed during uninstall.");
    if (DllInstallService.IsManaged(gameRoot)) throw new InvalidOperationException("Uninstall manifest was not removed.");
    Console.WriteLine("PASS: official EFF v" + version + " asset SHA-256, install, config preservation, backup restore, and modified-file preservation (" + outcome + ").");
}

static async Task VerifyOfficialRepairAssetAsync(string fixtureRoot)
{
    var (release, asset) = await GitHubReleaseService.GetLatestRepairAssetAsync(CancellationToken.None);
    if (release is null || asset is null) throw new InvalidOperationException("EFF Releases does not contain the Repair tool.");
    var version = GitHubReleaseService.RepairVersion(asset.name);
    if (version < new Version(0, 3, 0)) throw new InvalidOperationException("Repair is older than the EFF v1.9-compatible release: " + version);
    var package = Path.Combine(fixtureRoot, asset.name);
    await GitHubReleaseService.DownloadVerifiedAsync(asset, package, null, CancellationToken.None);
    using var archive = ZipFile.OpenRead(package);
    var paths = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (!paths.Contains("EFF.Repair.exe") || !paths.Contains("native/eff_resource_pack.exe"))
        throw new InvalidOperationException("The official Repair package is missing its app or compiler.");
    Console.WriteLine("PASS: EFF Release " + release.tag_name + " Repair v" + version + " asset SHA-256 and compiler payload.");
}

static async Task VerifyOfficialUpdateChecksAsync(string fixtureRoot)
{
    var dllVersion = await DllInstallService.GetLatestVersionAsync(CancellationToken.None)
        ?? throw new InvalidOperationException("EFF Releases has no recognizable DLL update asset.");
    var manager = await ManagerUpdateService.CheckAsync(CancellationToken.None);
    Console.WriteLine("PASS: GitHub update check found EFF v" + dllVersion + ".");
    if (manager.Release is null)
    {
        Console.WriteLine("INFO: manager update check reached GitHub, but the repository has no Latest Release to download.");
        return;
    }
    if (manager.Asset is null || manager.Version is null)
    {
        Console.WriteLine("INFO: manager release " + manager.Release.tag_name + " has no matching Windows update package.");
        return;
    }

    var package = Path.Combine(fixtureRoot, manager.Asset.name);
    var digest = await GitHubReleaseService.DownloadVerifiedAsync(manager.Asset, package, null, CancellationToken.None);
    using var archive = ZipFile.OpenRead(package);
    var paths = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (!paths.Contains("EFF.ModManager.exe") || paths.Contains("native/eff_resource_pack.exe"))
        throw new InvalidOperationException("The manager update package must contain the app and obtain the compiler from EFF shared tools.");
    Console.WriteLine("PASS: manager v" + manager.Version + " update package size/SHA-256 without a duplicate compiler (" + digest + ").");
}

static async Task VerifyLiveRepairAsync(string fixtureRoot)
{
    var settings = SettingsStore.Load();
    var game = Path.GetFullPath(settings.GamePath);
    var originalMod = Path.Combine(ModService.ModsRoot(game), "LZY");
    if (!GameDiscovery.IsGame(game) || !Directory.Exists(originalMod))
        throw new InvalidOperationException("The configured game or LZY test Mod was not found.");
    ModService.RequireFormat3(originalMod);
    var modCopy = Path.Combine(fixtureRoot, "repair-mod", "LZY");
    CopyDirectoryForTest(originalMod, modCopy);
    string[] Snapshot() => Directory.EnumerateFiles(modCopy, "*", SearchOption.AllDirectories)
        .Order(StringComparer.OrdinalIgnoreCase)
        .Select(path => Path.GetRelativePath(modCopy, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
        .ToArray();
    var before = Snapshot();
    var appAssemblyPath = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "EFF.ModManager", "bin", "Release", "net9.0-windows", "EFF.ModManager.dll"));
    var app = System.Reflection.Assembly.LoadFrom(appAssemblyPath);
    var progressLines = new List<string>();
    var progress = new InlineProgress<string>(progressLines.Add);
    var service = app.GetType("EffModManager.IntegratedRepairService", throwOnError: true)!;
    var repair = service.GetMethod("RepairAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var task = (Task)repair.Invoke(null, [game, "", new[] { modCopy }, progress, CancellationToken.None])!;
    await task;
    var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
    var repaired = (int)result.GetType().GetProperty("Repaired")!.GetValue(result)!;
    var failed = (int)result.GetType().GetProperty("Failed")!.GetValue(result)!;
    if (repaired != 1 || failed != 0 || !before.SequenceEqual(Snapshot()))
        throw new InvalidOperationException("Integrated Format 3 validation failed or changed author files: " + string.Join(" | ", progressLines));
    Console.WriteLine("PASS: actual service validated a copy of the installed Format 3 LZY Mod without an index or offline cache rebuild; installed Mod was untouched.");
}
static void CopyDirectoryForTest(string source, string destination)
{
    if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("The live repair test refuses to copy a reparse point: " + source);
    Directory.CreateDirectory(destination);
    foreach (var entry in Directory.EnumerateFileSystemEntries(source))
    {
        if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The live repair test refuses to copy a reparse point: " + entry);
        var target = Path.Combine(destination, Path.GetFileName(entry));
        if (Directory.Exists(entry)) CopyDirectoryForTest(entry, target);
        else File.Copy(entry, target);
    }
}

sealed class HttpRouteHandler(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri == null || !routes.TryGetValue(request.RequestUri.AbsoluteUri, out var response))
            throw new InvalidOperationException("Unexpected HTTP request: " + request.RequestUri);
        return Task.FromResult(response());
    }
}

sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
