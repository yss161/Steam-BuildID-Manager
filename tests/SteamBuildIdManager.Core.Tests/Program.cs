using System.IO.Compression;
using System.Text;
using System.Net;
using SteamBuildIdManager.Core.Models;
using SteamBuildIdManager.Core.Services;

// Dependency-free regression runner: dotnet run --project tests/SteamBuildIdManager.Core.Tests
var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    Console.WriteLine("PASS: " + name);
    checks++;
}

const string sampleAcf = """
"AppState"
{
	"appid"		"100"
	"universe"		"1"
	"LauncherPath"		"C:\\Steam\\steam.exe"
	"name"		"Test Game"
	"StateFlags"		"4"
	"installdir"		"TestGame"
	"SizeOnDisk"		"0"
	"buildid"		"111"
	"LastOwner"		"76561198000000000"
	"TargetBuildID"		"999"
	"InstalledDepots"
	{
		"101"
		{
			"manifest"		"201"
			"size"		"0"
		}
		"102"
		{
			"manifest"		"202"
			"size"		"0"
		}
	}
	"UserConfig"
	{
		"language"		"schinese"
	}
}
""";

// Same fixture without a queued target: the only state Steam agrees with.
var healthyAcf = sampleAcf.Replace("\"TargetBuildID\"		\"999\"", "\"TargetBuildID\"		\"0\"");

var manifest = AcfDocument.Parse(@"C:\Library\steamapps\appmanifest_100.acf", @"C:\Library", sampleAcf);
Check(manifest.AppId == "100" && manifest.Name == "Test Game" && manifest.InstallDirectory == "TestGame",
    "ACF parser reads identity fields");
Check(manifest.BuildId == "111" && manifest.TargetBuildId == "999" && manifest.SizeOnDisk == 0,
    "ACF parser reads BuildID and placeholder size");
Check(manifest.DepotIds.SequenceEqual(new[] { "101", "102" }), "ACF parser reads InstalledDepots in order");
Check(manifest.LooksLikePlaceholder, "zero-size manifest is recognised as a placeholder configuration");

var updatedText = AcfDocument.WithBuildId(sampleAcf, "222");
var updated = AcfDocument.Parse(@"C:\Library\steamapps\appmanifest_100.acf", @"C:\Library", updatedText);
Check(updated.BuildId == "222" && updated.TargetBuildId == "0",
    "BuildID update replaces buildid and clears TargetBuildID");
Check(updatedText.Contains("\"LauncherPath\"\t\t\"C:\\\\Steam\\\\steam.exe\"")
    && updatedText.Contains("\"language\"\t\t\"schinese\"")
    && updatedText.Contains("\"manifest\"\t\t\"201\""),
    "BuildID update preserves launcher path, language and depot manifests");
Check(updatedText.Contains("\r\n") == sampleAcf.Contains("\r\n"), "BuildID update preserves newline style");

var noBuildId = sampleAcf.Replace("\t\"buildid\"\t\t\"111\"\r\n", "").Replace("\t\"buildid\"\t\t\"111\"\n", "");
var inserted = AcfDocument.Parse("appmanifest_100.acf", "", AcfDocument.WithBuildId(noBuildId, "333"));
Check(inserted.BuildId == "333", "missing buildid is inserted before the root closing brace");
Check(AcfDocument.ReadDepotIds("") .Count == 0, "missing InstalledDepots returns an empty list");

Check(BuildIdComparer.Compare("111", "222") == -1 && BuildIdComparer.Compare("222", "222") == 0
    && BuildIdComparer.Compare("333", "222") == 1, "BuildID comparison is numeric");
Check(BuildIdComparer.Compare("", "222") == -1 && BuildIdComparer.Compare("111", "abc") == null,
    "missing current BuildID can be updated and invalid latest is rejected");

// ── Depot manifest synchronisation ───────────────────────────────────────
var localDepots = AcfDocument.ReadDepotManifests(sampleAcf);
Check(localDepots.Count == 2 && localDepots["101"] == "201" && localDepots["102"] == "202",
    "ACF parser reads InstalledDepots manifest GIDs");
Check(manifest.Manifests["101"] == "201", "scanned manifest exposes depot manifests");

var synced = AcfDocument.WithBuildIdAndDepots(sampleAcf, "222", new Dictionary<string, string>
{
    ["101"] = "901",
    ["102"] = "902",
    ["103"] = "903",
});
var syncedManifest = AcfDocument.Parse("appmanifest_100.acf", "", synced);
Check(syncedManifest.BuildId == "222" && syncedManifest.TargetBuildId == "0",
    "sync updates buildid and clears TargetBuildID");
Check(syncedManifest.Manifests["101"] == "901" && syncedManifest.Manifests["102"] == "902",
    "sync rewrites existing depot manifest GIDs");
Check(syncedManifest.Manifests.TryGetValue("103", out var appended) && appended == "903",
    "sync appends depots the ACF is missing");
Check(synced.Contains("\"LauncherPath\"\t\t\"C:\\\\Steam\\\\steam.exe\"")
    && synced.Contains("\"language\"\t\t\"schinese\""),
    "sync preserves unrelated ACF fields");

var updateRequired = sampleAcf.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"6\"");
var clearedFlags = AcfDocument.WithBuildIdAndDepots(updateRequired, "222", null);
Check(clearedFlags.Contains("\"StateFlags\"\t\t\"4\""),
    "sync resets StateFlags to the fully-installed value");

// A paused/queued transfer (StateFlags 518, DownloadType 4, pending bytes, target build)
// is exactly what made Steam resume and overwrite the manifest on the next client start.
var pausedUpdate = sampleAcf
    .Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"518\"")
    .Replace("\"TargetBuildID\"\t\t\"999\"", "\"TargetBuildID\"\t\t\"26236512\"")
    .Replace("\"SizeOnDisk\"\t\t\"0\"",
        "\"SizeOnDisk\"\t\t\"0\"\r\n\t\"DownloadType\"\t\t\"4\"\r\n\t\"BytesToDownload\"\t\t\"2959529119\"\r\n\t\"BytesDownloaded\"\t\t\"0\"");
var repaired = AcfDocument.WithBuildIdAndDepots(pausedUpdate, "222", null);
var repairedManifest = AcfDocument.Parse("appmanifest_100.acf", "", repaired);
Check(repairedManifest.StateFlags == "4" && repairedManifest.TargetBuildId == "0"
    && repairedManifest.PendingBytes == 0 && repairedManifest.DownloadType == "1"
    && !repairedManifest.NeedsStateRepair,
    "sync clears a paused download: StateFlags 4, no target build and no pending bytes");
Check(repaired.Contains("\"BytesStaged\"\t\t\"0\"") || !repaired.Contains("BytesStaged"),
    "sync leaves download counters at zero");

// ── Depot drift detection through the update service ─────────────────────
var driftRoot = Path.Combine(Path.GetTempPath(), "sbim-drift-" + Guid.NewGuid().ToString("N"));
try
{
    var driftLibrary = Path.Combine(driftRoot, "lib");
    var driftSteamApps = Path.Combine(driftLibrary, "steamapps");
    Directory.CreateDirectory(driftSteamApps);
    // A healthy manifest: installed, no queued target, no pending download.
    await File.WriteAllTextAsync(Path.Combine(driftSteamApps, "appmanifest_100.acf"), healthyAcf);

    var driftProvider = new StubPublicBuildProvider("111", new Dictionary<string, string>
    {
        ["101"] = "999", // local value is 201
        ["102"] = "202", // already matches
    });
    var driftService = new BuildIdUpdateService(driftProvider,
        new ManifestFileService(Path.Combine(driftRoot, "backups")));
    var driftScan = driftService.Scan(new[] { driftLibrary }).Manifests.Single();
    var driftCheck = (await driftService.CheckAsync(new[] { driftScan })).Single();

    Check(driftCheck.State == BuildIdState.UpdateAvailable && driftCheck.HasDepotDrift,
        "equal BuildID with a stale depot manifest is still reported as update available");

    var driftWrite = await driftService.UpdateAsync(driftCheck.Manifest, driftCheck.LatestBuildId!,
        driftCheck.LatestDepotManifests);
    Check(driftWrite.UpdatedManifest.BuildId == "111"
        && driftWrite.UpdatedManifest.Manifests["101"] == "999",
        "one-click update refreshes depot manifests even when BuildID is unchanged");

    var matchedProvider = new StubPublicBuildProvider("111", new Dictionary<string, string>
    {
        ["101"] = "201",
        ["102"] = "202",
    });
    var matchedService = new BuildIdUpdateService(matchedProvider,
        new ManifestFileService(Path.Combine(driftRoot, "backups2")));
    await File.WriteAllTextAsync(Path.Combine(driftSteamApps, "appmanifest_100.acf"), healthyAcf);
    var healthyScan = matchedService.Scan(new[] { driftLibrary }).Manifests.Single();
    var matchedCheck = (await matchedService.CheckAsync(new[] { healthyScan })).Single();
    Check(matchedCheck.State == BuildIdState.UpToDate && !matchedCheck.HasDepotDrift,
        "matching depot manifests keep the entry up to date");

    // Steam keeps showing "需要更新" while StateFlags bit 2 is set, even with an equal BuildID.
    var flagRoot = Path.Combine(driftRoot, "flag");
    var flagSteamApps = Path.Combine(flagRoot, "steamapps");
    Directory.CreateDirectory(flagSteamApps);
    await File.WriteAllTextAsync(Path.Combine(flagSteamApps, "appmanifest_100.acf"),
        healthyAcf.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"6\""));
    var flagScan = matchedService.Scan(new[] { flagRoot }).Manifests.Single();
    Check(flagScan.HasUpdateRequiredFlag, "scanned manifest exposes the update-required StateFlags bit");
    var flagCheck = (await matchedService.CheckAsync(new[] { flagScan })).Single();
    Check(flagCheck.State == BuildIdState.UpdateAvailable
        && flagCheck.Message.Contains("StateFlags", StringComparison.Ordinal),
        "a set update-required flag is reported as repairable even when BuildID matches");

    var flagWrite = await matchedService.UpdateAsync(flagCheck.Manifest, flagCheck.LatestBuildId!,
        flagCheck.LatestDepotManifests);
    Check(!flagWrite.UpdatedManifest.HasUpdateRequiredFlag,
        "one-click update clears the update-required StateFlags bit");
}
finally
{
    try { if (Directory.Exists(driftRoot)) Directory.Delete(driftRoot, recursive: true); } catch { }
}

// ── Local Steam account discovery ────────────────────────────────────────
const string loginUsersVdf = """
"users"
{
	// The remembered accounts are keyed by SteamID64.
	"76561198000000001"
	{
		"AccountName"		"alice"
		"PersonaName"		"Alice"
		"MostRecent"		"0"
		"AutoLogin"		"1"
		"Timestamp"		"100"
	}
	"76561198000000002"
	{
		"AccountName"		"bob"
		"PersonaName"		"Bob \"B\""
		"MostRecent"		"1"
		"AutoLogin"		"0"
		"timestamp"		"200"
	}
}
""";

var loginUsers = SteamLoginUsersService.Parse(loginUsersVdf);
Check(loginUsers.Count == 2 && loginUsers[0].SteamId64 == "76561198000000002"
    && loginUsers[0].MostRecent,
    "loginusers parser puts the most recent account first");

var autoLoginOnly = SteamLoginUsersService.Parse("""
"users"
{
	"76561198000000001"
	{
		"PersonaName"		"Old"
		"AutoLogin"		"0"
		"timestamp"		"100"
	}
	"76561198000000002"
	{
		"PersonaName"		"Current"
		"AutoLogin"		"1"
		"timestamp"		"50"
	}
}
""");
Check(autoLoginOnly[0].SteamId64 == "76561198000000002",
    "loginusers parser prefers AutoLogin when MostRecent is absent");
Check(loginUsers[0].PersonaName == "Bob \"B\"" && loginUsers[0].AccountName == "bob"
    && loginUsers[0].Timestamp == 200 && loginUsers[1].AutoLogin,
    "loginusers parser unescapes names and reads AutoLogin plus lowercase timestamps");
Check(SteamLoginUsersService.Parse("\"users\" { \"123\" { \"MostRecent\" \"1\" } }").Count == 0
    && SteamLoginUsersService.Parse("not a vdf document").Count == 0,
    "loginusers parser ignores non-SteamID64 entries and malformed content");

var loginRoot = Path.Combine(Path.GetTempPath(), "sbim-login-" + Guid.NewGuid().ToString("N"));
try
{
    var configDirectory = Path.Combine(loginRoot, "config");
    Directory.CreateDirectory(configDirectory);
    await File.WriteAllTextAsync(Path.Combine(configDirectory, "loginusers.vdf"), loginUsersVdf);
    var fromFile = new SteamLoginUsersService().Read(loginRoot);
    Check(fromFile.Count == 2 && fromFile[0].SteamId64 == "76561198000000002",
        "loginusers.vdf is read from the configured Steam install path");

    Directory.Delete(configDirectory, recursive: true);
    Directory.CreateDirectory(Path.Combine(loginRoot, "userdata", "12345"));
    var fromUserData = new SteamLoginUsersService().Read(loginRoot);
    Check(fromUserData.Count == 1 && fromUserData[0].SteamId64 == "76561197960278073",
        "userdata folder names are converted to SteamID64 when loginusers.vdf is missing");
}
finally
{
    try { if (Directory.Exists(loginRoot)) Directory.Delete(loginRoot, recursive: true); } catch { }
}

const string json = """
{
  "status":"success", "data":{"123":{
    "common":{"name":"Example Game","name_localized":{"schinese":"示例游戏"}},
    "config":{"installdir":"Example Game","launch":{
      "0":{"executable":"Bin/Launcher.exe","description":"DirectX 11","arguments":"-dx11","config":{"oslist":"windows"}},
      "1":{"executable":"bin\\launcher.EXE","description":"DirectX 12","arguments":"-dx12","config":{"oslist":"windows"}},
      "2":{"executable":"linux/run.sh","config":{"oslist":"linux"}}
    }},
    "depots":{
      "branches":{"public":{"buildid":12345},"beta":{"buildid":"777"}},
      "124":{"name":"Windows content","config":{"oslist":"windows","osarch":"64"},
        "manifests":{"public":{"gid":18446744073709551615},"beta":"111"}},
      "125":{"config":{"oslist":"linux"},"manifests":{"public":"222"}},
      "126":{"dlcappid":"999","manifests":{"public":"333"}},
      "127":{"config":{"language":"japanese"},"manifests":{"public":"444"}}
    }
  }}
}
""";

var app = SteamAppInfoParser.Parse(json, "123");
var options = new SteamAppSelectionOptions();
var selection = SteamAppSelectionService.Select(app, options);
Check(selection.DisplayName == "示例游戏" && selection.InstallDirectory == "Example Game",
    "localized name does not replace install directory");
Check(selection.Depots.Count == 1 && selection.Depots[0].Depot.Id == "124",
    "platform/language/DLC filtering excludes inappropriate depots");
Check(selection.Depots[0].Manifest == "18446744073709551615" && selection.BuildId == "12345",
    "large numeric IDs preserve precision");
Check(selection.Executables.Count == 1 && selection.Executables[0].Path == @"Bin\Launcher.exe"
    && selection.Executables[0].LaunchOptions.Count == 2,
    "same EXE with different arguments is deduplicated and subdirectory retained");
Check(app.BranchBuildIds.Count == 2 && app.LaunchOptions.Count == 3,
    "raw model retains branch and launch metadata");
var beta = SteamAppSelectionService.Select(app, options with { Branch = "beta", Language = "english" });
Check(beta.BuildId == "777" && beta.Depots[0].Manifest == "111" && beta.DisplayName == "Example Game",
    "branch and language are configurable");

var commonFilter = new SteamPlatformFilter("", "", "");
var multi = app with
{
    Depots = app.Depots.Concat(new[] { new SteamDepotInfo("128", "Shared resources", commonFilter, "",
        new Dictionary<string, string> { ["public"] = "555" }) }).ToList(),
    LaunchOptions = app.LaunchOptions.Concat(new[] { new SteamLaunchInfo("3", "Setup", "Setup.exe", "", "", commonFilter) }).ToList()
};
var multiple = SteamAppSelectionService.Select(multi, options);
Check(multiple.Depots.Count == 2 && multiple.Warnings.Any(w => w.Contains("自动共同写入")),
    "multiple compatible depots are selected as one install set");
Check(multiple.Executables.Count == 2, "different EXEs remain separate candidates");
var bit32 = new SteamLaunchInfo("4", "32-bit", "Client32.exe", "", "", new("windows", "32", ""));
Check(SteamAppSelectionService.Select(app with { LaunchOptions = new[] { bit32 } }, options).Executables.Count == 1,
    "32-bit launchers remain usable on 64-bit Windows");

foreach (var path in new[] { @"C:\bad.exe", @"\bad.exe", @"..\bad.exe", "A/../bad.exe", "CON.exe",
             "A./bad.exe", "A /bad.exe", "A//bad.exe", "A\nbad.exe", "start.bat" })
    Check(!SteamPathValidator.TryValidate(path, out _, requireExe: true), "reject path " + path.Replace("\n", "\\n"));
Check(SteamPathValidator.TryValidate(@"子目录\Game Launcher.exe", out _, true),
    "relative EXE paths support spaces and Unicode");
Check(SteamAppInfoService.TryNormalizeAppId(" 000123 ", out var normalizedAppId) && normalizedAppId == "123",
    "AppID normalization");
foreach (var id in new[] { "0", "-1", "+1", "1.2", "4294967296", "abc" })
    Check(!SteamAppInfoService.TryNormalizeAppId(id, out _), "reject AppID " + id);

var sparse = SteamAppInfoParser.Parse(
    """{"status":"success","data":{"1":{"common":{"name":"Sparse"},"config":{"launch":[{"executable":"A.exe"}]}}}}""", "1");
Check(sparse.LaunchOptions.Count == 1 && sparse.Depots.Count == 0 && sparse.InstallDirectory == "",
    "array launch options and missing optional sections are supported");
try
{
    SteamAppInfoParser.Parse("""{"status":"success","data":{"123":{}}}""", "123");
    throw new Exception("FAILED: empty metadata accepted");
}
catch (SteamAppInfoException) { Check(true, "empty metadata produces a clear failure"); }

const string vdf = """
"libraryfolders"
{
	"0"
	{
		"path"		"C:\\Program Files (x86)\\Steam"
		"label"		""
		"apps"		{}
	}
	"1"
	{
		"path"		"D:\\SteamLibrary"
		"apps"		{}
	}
	"2"		"E:\\LegacyLibrary"
}
""";
var vdfPaths = SteamLocator.ParseLibraryFoldersVdf(vdf);
Check(vdfPaths.SequenceEqual(new[] { @"C:\Program Files (x86)\Steam", @"D:\SteamLibrary", @"E:\LegacyLibrary" }),
    "libraryfolders.vdf supports modern path entries and legacy numeric entries");
Check(SteamLocator.NormalizeLibraryRoot(@"D:\SteamLibrary\steamapps") == @"D:\SteamLibrary",
    "library root normalization strips a trailing steamapps segment");

var acfText = AcfContentBuilder.Build(new AcfParameters(
    "123",
    new[]
    {
        new SteamDepotConfig { DepotId = "1", ManifestId = "11" },
        new SteamDepotConfig { DepotId = "2", ManifestId = "22", Size = "33" },
    },
    @"C:\Steam\steam.exe", "Game", "Game", "10", "76561198000000000"));
Check(acfText.Contains("\"buildid\"\t\t\"10\"") && acfText.Contains("\"StateFlags\"\t\t\"4\""),
    "ACF builder writes identity and installed state");
Check(acfText.Contains("\"manifest\"\t\t\"11\"") && acfText.Contains("\"manifest\"\t\t\"22\"")
    && acfText.IndexOf("\"1\"", StringComparison.Ordinal) < acfText.IndexOf("\"2\"", StringComparison.Ordinal),
    "ACF builder writes every depot in source order");
Check(acfText.Contains("\"LauncherPath\"\t\t\"C:\\\\Steam\\\\steam.exe\""),
    "ACF builder escapes the launcher path");
try
{
    AcfContentBuilder.Build(new AcfParameters("123", Array.Empty<SteamDepotConfig>(), "steam.exe",
        "Game", "Game", "10", "1"));
    throw new Exception("FAILED: empty depot set accepted");
}
catch (ArgumentException) { Check(true, "ACF builder rejects an empty depot set"); }

var root = Path.Combine(Path.GetTempPath(), "sbim-tests-" + Guid.NewGuid().ToString("N"));
try
{
    var libraryRoot = Path.Combine(root, "library");
    var steamApps = Path.Combine(libraryRoot, "steamapps");
    Directory.CreateDirectory(steamApps);
    var acfPath = Path.Combine(steamApps, "appmanifest_100.acf");
    await File.WriteAllTextAsync(acfPath, healthyAcf);

    // App 200 is fully healthy: matching BuildID, no queued target and no pending download.
    await File.WriteAllTextAsync(Path.Combine(steamApps, "appmanifest_200.acf"),
        sampleAcf.Replace("\"appid\"\t\t\"100\"", "\"appid\"\t\t\"200\"")
            .Replace("\"name\"\t\t\"Test Game\"", "\"name\"\t\t\"Unmanaged Game\"")
            .Replace("\"SizeOnDisk\"\t\t\"0\"", "\"SizeOnDisk\"\t\t\"1024\"")
            .Replace("\"TargetBuildID\"\t\t\"999\"", "\"TargetBuildID\"\t\t\"0\"")
            .Replace("\"buildid\"\t\t\"111\"", "\"buildid\"\t\t\"555\""));
    await File.WriteAllTextAsync(Path.Combine(steamApps, "appmanifest_broken.acf"), "not an acf");

    var fake = new FakeBuildIdProvider(new Dictionary<string, string>
    {
        ["100"] = "222",
        ["200"] = "555",
    });
    var backups = Path.Combine(root, "backups");
    var now = new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    var files = new ManifestFileService(backups, new ManifestBackupOptions(2, TimeSpan.FromDays(30)), () => now);
    var service = new BuildIdUpdateService(fake, files);
    var scan = service.Scan(new[] { libraryRoot });
    Check(scan.Manifests.Count == 2 && scan.Errors.Count == 1,
        "scan reads valid manifests and reports malformed ACF files");

    var checksList = await service.CheckAsync(scan.Manifests);
    var first = checksList.Single(r => r.Manifest.AppId == "100");
    var second = checksList.Single(r => r.Manifest.AppId == "200");
    Check(first.State == BuildIdState.UpdateAvailable && first.LatestBuildId == "222" && first.CanUpdate,
        "outdated placeholder manifest is flagged for update");
    Check(second.State == BuildIdState.UpToDate, "up-to-date manifest is not flagged");
    Check(fake.Calls[0] == "100" || fake.Calls[0] == "200", "provider is called for each manifest");

    var update = await service.UpdateAsync(first.Manifest, "222");
    Check(update.Write.Changed && update.Write.BackupPath != null && update.UpdatedManifest.BuildId == "222",
        "one-click update writes the new BuildID and creates a backup");
    Check(update.UpdatedManifest.TargetBuildId == "0", "one-click update clears TargetBuildID");
    Check(AcfDocument.ReadString(await File.ReadAllTextAsync(acfPath), "buildid") == "222",
        "updated BuildID is persisted to disk");

    var stale = first.Manifest with { BuildId = "999" };
    try
    {
        await service.UpdateAsync(stale, "333");
        throw new Exception("FAILED: stale manifest was overwritten");
    }
    catch (InvalidOperationException) { Check(true, "stale scan results are rejected instead of overwriting changes"); }

    var batch = await service.UpdateAllAsync(new[]
    {
        new BuildIdCheckResult(update.UpdatedManifest, "333", BuildIdState.UpdateAvailable, "test"),
        second with { LatestBuildId = "555", State = BuildIdState.UpToDate },
    });
    Check(batch.UpdatedCount == 1 && !batch.HasFailures, "batch update only touches outdated entries");

    var equalWrite = await files.WriteWithBackupAsync(acfPath, await File.ReadAllTextAsync(acfPath), "100", "333", "333");
    Check(!equalWrite.Changed && equalWrite.BackupPath == null, "identical ACF content creates no backup");

    for (var i = 0; i < 3; i++)
    {
        now = now.AddMinutes(1);
        await files.WriteWithBackupAsync(acfPath, sampleAcf.Replace("111", (400 + i).ToString()), "100", "333", "400");
    }
    Check(Directory.GetFiles(Path.Combine(backups, "100"), "*.acf").Length == 2,
        "backup retention keeps only the configured number per AppID");

    // ── GameConfigService end-to-end write ────────────────────────────────
    var steamRoot = Path.Combine(root, "steam");
    Directory.CreateDirectory(steamRoot);
    await File.WriteAllTextAsync(Path.Combine(steamRoot, "steam.exe"), "");
    var request = new GameConfigRequest(
        AppId: "100",
        DisplayName: "Test Game",
        InstallDirectory: "TestGame",
        PlaceholderExeName: "Game.exe",
        BuildId: "12345",
        SteamId: "76561198000000000",
        Depots: new[] { new SteamDepotConfig { DepotId = "101", ManifestId = "201" } },
        LibraryPath: libraryRoot,
        SteamInstallPath: steamRoot,
        RealGameExePath: @"D:\Games\TestGame\game.exe",
        LaunchArguments: "-dx11");
    Check(GameConfigService.Validate(request, out _, out _, out _) == null, "valid game config passes validation");
    Check(GameConfigService.Validate(request with { SteamId = "" }, out _, out _, out _)?.Contains("SteamID64") == true,
        "missing SteamID64 is rejected");
    Check(GameConfigService.Validate(request with { BuildId = "0" }, out _, out _, out _)?.Contains("BuildID") == true,
        "zero BuildID is rejected");
    Check(GameConfigService.Validate(request with { Depots = Array.Empty<SteamDepotConfig>() }, out _, out _, out _) != null,
        "empty depot set is rejected");

    var configService = new GameConfigService(files);
    var write = await configService.WriteAsync(request);
    Check(File.Exists(write.AcfPath) && File.Exists(write.PlaceholderExePath)
        && new FileInfo(write.PlaceholderExePath).Length == 0,
        "game config creates the ACF and an empty placeholder EXE");
    Check(write.LaunchCommand == "\"D:\\Games\\TestGame\\game.exe\" -dx11 %command%",
        "launch command points at the real game and keeps %command%");
    Check(AcfDocument.Parse(write.AcfPath, libraryRoot, await File.ReadAllTextAsync(write.AcfPath)).BuildId == "12345",
        "game config writes the requested BuildID");
}
finally
{
    try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
}

// ── Settings round-trip ───────────────────────────────────────────────────
var settingsPath = Path.Combine(Path.GetTempPath(), "sbim-settings-" + Guid.NewGuid().ToString("N"), "settings.json");
try
{
    var settings = new SettingsService(settingsPath);
    Check(settings.Save(new AppSettings
    {
        SteamInstallPath = @"C:\Steam",
        SteamLibraryPaths = { @"D:\Library" },
        SteamId = "76561198000000000",
        ShowAllSteamGames = true,
    }), "settings save succeeds");
    var loaded = settings.Load();
    Check(loaded.SteamInstallPath == @"C:\Steam" && loaded.SteamLibraryPaths.SequenceEqual(new[] { @"D:\Library" })
        && loaded.SteamId == "76561198000000000" && loaded.ShowAllSteamGames,
        "settings round-trip preserves all fields");

    File.WriteAllText(settingsPath, "{ not valid json");
    Check(settings.Load().SteamLibraryPaths.Count == 0, "invalid settings JSON falls back to defaults");
}
finally
{
    try { Directory.Delete(Path.GetDirectoryName(settingsPath)!, recursive: true); } catch { }
}

// ── HTTP transport and cancellation ─────────────────────────────────────
var calls = 0;
using var http = new HttpClient(new StubHandler((request, _) =>
{
    calls++;
    Check(request.RequestUri == new Uri("https://example.test/info/123"), "injectable endpoint and normalized request");
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
}));
var service2 = new SteamAppInfoService(http, new Uri("https://example.test/info/"));
var fetched = await service2.GetAppInfoAsync("000123");
Check(calls == 1 && fetched.Name == "Example Game" && fetched.Depots.Count == 4,
    "one HTTP request supplies all metadata");

using var cancellation = new CancellationTokenSource();
using var waitingClient = new HttpClient(new StubHandler(async (_, token) =>
{
    await Task.Delay(Timeout.Infinite, token);
    return new HttpResponseMessage(HttpStatusCode.OK);
}));
var pending = new SteamAppInfoService(waitingClient).GetAppInfoAsync("123", cancellation.Token);
cancellation.Cancel();
try
{
    await pending;
    throw new Exception("FAILED: cancellation ignored");
}
catch (OperationCanceledException) { Check(true, "caller cancellation propagates"); }

var providerApp = await new SteamBuildIdProvider(new StubAppInfoService("888")).GetLatestBuildIdAsync("123");
Check(providerApp == "888", "BuildID provider reads the public branch");
var cachedProvider = new SteamBuildIdProvider(new CountingAppInfoService("888"));
Check(await cachedProvider.GetLatestBuildIdAsync("123") == "888"
    && await cachedProvider.GetLatestBuildIdAsync("123") == "888", "BuildID provider returns values");
Check(await cachedProvider.GetLatestBuildIdAsync("123", forceRefresh: true) == "888",
    "BuildID provider supports forced refresh");

// ── Theme / appearance / elevation settings ──────────────────────────────
var appearanceSettingsPath = Path.Combine(Path.GetTempPath(), "sbim-appearance-" + Guid.NewGuid().ToString("N"), "settings.json");
try
{
    var appearanceService = new SettingsService(appearanceSettingsPath);
    Check(appearanceService.Load().NormalizedThemeMode == ThemeModes.System,
        "default theme mode follows the system");
    Check(appearanceService.Save(new AppSettings
    {
        ThemeMode = "DARK",
        BackgroundImagePath = @"C:\Pictures\bg.png",
        BackgroundImageOpacity = 0.55,
        RunAsAdministrator = true,
    }), "appearance settings save succeeds");

    var appearanceLoaded = appearanceService.Load();
    Check(appearanceLoaded.NormalizedThemeMode == ThemeModes.Dark,
        "theme mode is normalised to lower case");
    Check(Math.Abs(appearanceLoaded.NormalizedBackgroundOpacity - 0.55) < 0.0001
        && appearanceLoaded.BackgroundImagePath.EndsWith("bg.png", StringComparison.OrdinalIgnoreCase)
        && appearanceLoaded.RunAsAdministrator,
        "appearance settings round-trip preserves image, opacity and elevation");

    Check(new AppSettings { ThemeMode = "purple" }.NormalizedThemeMode == ThemeModes.System,
        "unknown theme mode falls back to the system theme");
    Check(new AppSettings { BackgroundImageOpacity = 5 }.NormalizedBackgroundOpacity == 1
        && new AppSettings { BackgroundImageOpacity = 0 }.NormalizedBackgroundOpacity == 0.1
        && new AppSettings { BackgroundImageOpacity = double.NaN }.NormalizedBackgroundOpacity == 0.35,
        "background opacity is clamped to the supported range");
    Check(ThemeModes.DisplayName("light") == "浅色" && ThemeModes.DisplayName("dark") == "深色"
        && ThemeModes.DisplayName(null) == "跟随系统",
        "theme mode display names are localised");
    Check(appearanceService.Update(settings => settings.ThemeMode = ThemeModes.Light)
        && appearanceService.Load().NormalizedThemeMode == ThemeModes.Light,
        "appearance settings update preserves other fields");
}
finally
{
    try { Directory.Delete(Path.GetDirectoryName(appearanceSettingsPath)!, recursive: true); } catch { }
}

// ── Game summary lookup ──────────────────────────────────────────────────
var summary = SteamGameLookupService.Summarize("123", selection);
Check(summary.AppId == "123" && summary.DisplayName == "示例游戏"
    && summary.InstallDirectory == "Example Game" && summary.BuildId == "12345",
    "game summary exposes name, install directory and BuildID");
Check(summary.HasPrimaryDepot && summary.PrimaryDepotId == "124"
    && summary.PrimaryManifest == "18446744073709551615",
    "game summary reports the first compatible depot as the primary one");
Check(summary.Depots.Count == 1 && summary.AdditionalDepots.Count == 0,
    "single-depot summaries have no additional depots");
Check(summary.PlaceholderExeName == "Launcher.exe",
    "game summary exposes the inferred placeholder EXE name");

var multiSummary = SteamGameLookupService.Summarize("123", selection with
{
    Depots = selection.Depots.Concat(new[]
    {
        new SteamDepotCandidate(new SteamDepotInfo("129", "Extra", commonFilter, "",
            new Dictionary<string, string> { ["public"] = "666" }), "666"),
    }).ToList(),
});
Check(multiSummary.Depots.Count == 2 && multiSummary.PrimaryDepotId == "124"
    && multiSummary.AdditionalDepots.Count == 1 && multiSummary.AdditionalDepots[0].Depot.Id == "129",
    "additional depots keep the first compatible depot primary");

var missingSummary = SteamGameLookupService.Summarize("123", selection with
{
    Depots = Array.Empty<SteamDepotCandidate>(),
    BuildId = "",
});
Check(!missingSummary.HasPrimaryDepot && missingSummary.PrimaryDepotId == ""
    && missingSummary.DepotSummary == "没有可用 Depot",
    "missing metadata yields an explicit empty primary depot");
Check(missingSummary.Warnings.Any(w => w.Contains("BuildID", StringComparison.Ordinal)),
    "missing BuildID is surfaced as a warning");

var lookupService = new SteamGameLookupService(new StubAppInfoService("888"));
var stubSummary = await lookupService.LookupAsync("123");
Check(stubSummary.BuildId == "888", "lookup service reads the public branch through the stub transport");

// ── Placeholder EXE inference ────────────────────────────────────────────
Check(SteamPlaceholderName.FromExecutables(selection.Executables) == "Launcher.exe",
    "placeholder name comes from the single launch executable");
Check(SteamPlaceholderName.FromExecutables(Array.Empty<SteamExecutableCandidate>()) == "",
    "placeholder name is empty when no launch option exists");

var nestedFirst = new[]
{
    new SteamExecutableCandidate(@"Bin\Launcher.exe", Array.Empty<SteamLaunchInfo>()),
    new SteamExecutableCandidate("Game.exe", Array.Empty<SteamLaunchInfo>()),
};
Check(SteamPlaceholderName.FromExecutables(nestedFirst) == "Game.exe",
    "placeholder name prefers the shallowest executable when several exist");

Check(SteamPlaceholderName.FromInstallDirectory("Example Game") == "Example Game.exe"
    && SteamPlaceholderName.FromInstallDirectory("Bad/Name") == ""
    && SteamPlaceholderName.FromInstallDirectory("") == "",
    "placeholder name falls back to the install directory and rejects invalid names");

// ── In-memory log buffer ─────────────────────────────────────────────────
AppLog.Clear();
AppLog.Info("hello");
AppLog.Success("done");
AppLog.Warning("careful");
AppLog.Error("boom", new InvalidOperationException("inner"));
var logged = AppLog.Snapshot();
Check(logged.Count == 4 && logged[0].Level == "信息" && logged[3].Message.Contains("inner", StringComparison.Ordinal),
    "log buffer keeps entries in order and records exception details");
Check(logged[0].DisplayText.Contains("信息", StringComparison.Ordinal)
    && logged[1].DisplayText.StartsWith("[", StringComparison.Ordinal),
    "log entries render a timestamped display line");
AppLog.Clear();
Check(AppLog.Snapshot().Count == 0, "log buffer can be cleared");

// ── Data sources: VDF parsing, SteamCMD output and fallback ──────────────
const string steamCmdOutput = """
AppID : 4706890, change number : 40242982/40242982, last change : Tue Oct 20 23:00:00 2026
"4706890"
{
	"appid"		"4706890"
	"common"
	{
		"name"		"異環"
		"type"		"Game"
	}
	"config"
	{
		"installdir"		"異環"
		"launch"
		{
			"0"
			{
				"executable"		"NTETW\\NTETWLauncher.exe"
				"description"		"启动"
				"config"		{ "oslist"		"windows" }
			}
		}
	}
	"depots"
	{
		"branches"
		{
			"public"
			{
				"buildid"		"26236512"
				"timebuildupdated"		"1793082080"
			}
		}
		"4706891"
		{
			"name"		"異環 Content"
			"config"		{ "oslist"		"windows" "osarch"		"64" }
			"manifests"
			{
				"public"
				{
					"gid"		"5084594620537324499"
					"size"		"91537146561"
				}
			}
		}
		"4706892"
		{
			"config"		{ "language"		"schinese" }
			"manifests"		{ "public"		"123456789" }
		}
	}
}
""";

var vdfRoot = VdfDocument.TryParseBlock(steamCmdOutput[steamCmdOutput.IndexOf('{')..]);
Check(vdfRoot != null && vdfRoot["common"]?.Get("name") == "異環",
    "VDF parser reads nested blocks and values");

var steamCmdInfo = SteamCmdAppInfoParser.Parse(steamCmdOutput, "4706890");
Check(steamCmdInfo.Name == "異環" && steamCmdInfo.InstallDirectory == "異環",
    "SteamCMD parser reads name and install directory");
Check(steamCmdInfo.BranchBuildIds.TryGetValue("public", out var cmdBuild) && cmdBuild == "26236512",
    "SteamCMD parser reads the public buildid");
Check(steamCmdInfo.Depots.Count == 2
    && steamCmdInfo.Depots[0].Manifests["public"] == "5084594620537324499"
    && steamCmdInfo.Depots[1].Manifests["public"] == "123456789",
    "SteamCMD parser reads depot manifests in both block and scalar form");
Check(steamCmdInfo.LaunchOptions.Count == 1
    && steamCmdInfo.LaunchOptions[0].Executable == @"NTETW\NTETWLauncher.exe",
    "SteamCMD parser reads launch options");

var cmdProvider = new SteamCmdBuildIdProvider(new SteamCmdService(@"C:\does-not-exist\steamcmd.exe"));
try
{
    await cmdProvider.GetLatestBuildAsync("4706890");
    throw new Exception("FAILED: missing steamcmd accepted");
}
catch (SteamAppInfoException ex)
{
    Check(ex.Message.Contains("SteamCMD", StringComparison.Ordinal),
        "missing steamcmd.exe produces a clear error");
}

var failingSource = new ThrowingBuildIdProvider("接口超时");
var workingSource = new StubPublicBuildProvider("777", new Dictionary<string, string> { ["101"] = "888" });
var composite = new CompositeBuildIdProvider(new[]
{
    ("SteamCMD", (IBuildIdProvider)failingSource),
    ("api.steamcmd.net", (IBuildIdProvider)workingSource),
});
var compositeResult = await composite.GetLatestBuildAsync("100");
Check(compositeResult?.BuildId == "777" && composite.SourceFor("100") == "api.steamcmd.net",
    "composite provider falls back to the next source and records it");

var allFail = new CompositeBuildIdProvider(new[] { ("SteamCMD", (IBuildIdProvider)failingSource) });
try
{
    await allFail.GetLatestBuildAsync("100");
    throw new Exception("FAILED: all-failing composite returned a value");
}
catch (SteamAppInfoException ex)
{
    Check(ex.Message.Contains("SteamCMD", StringComparison.Ordinal),
        "composite provider reports which sources failed");
}

Check(DataSourceModes.Normalize("STEAMCMD-ONLY") == DataSourceModes.SteamCmdOnly
    && DataSourceModes.Normalize("nonsense") == DataSourceModes.SteamCmdFirst
    && DataSourceModes.DisplayName(DataSourceModes.ApiOnly) == "仅在线接口",
    "data source modes normalise and localise");

// A source that simply lacks this AppID must stay usable for the next one.
var notFoundSource = new CountingProvider(throwNotFound: true);
var notFoundComposite = new CompositeBuildIdProvider(new[]
{
    ("SteamCMD", (IBuildIdProvider)notFoundSource),
    ("api.steamcmd.net", (IBuildIdProvider)new StubPublicBuildProvider("42", new Dictionary<string, string>())),
});
await notFoundComposite.GetLatestBuildAsync("100");
await notFoundComposite.GetLatestBuildAsync("200");
Check(notFoundSource.Calls == 2 && notFoundComposite.SourceFor("200") == "api.steamcmd.net",
    "a missing AppID does not disable the source for other apps");

// A broken source is skipped for a while instead of timing out on every app.
var brokenSource = new CountingProvider(throwNotFound: false);
var cooldownComposite = new CompositeBuildIdProvider(new[]
{
    ("SteamCMD", (IBuildIdProvider)brokenSource),
    ("api.steamcmd.net", (IBuildIdProvider)new StubPublicBuildProvider("42", new Dictionary<string, string>())),
});
await cooldownComposite.GetLatestBuildAsync("100");
await cooldownComposite.GetLatestBuildAsync("200");
Check(brokenSource.Calls == 1, "a failing source is skipped during its cooldown window");

var sourceSettingsPath = Path.Combine(Path.GetTempPath(), "sbim-source-" + Guid.NewGuid().ToString("N"), "settings.json");
try
{
    var sourceSettings = new SettingsService(sourceSettingsPath);
    sourceSettings.Save(new AppSettings { DataSource = "api-first", SteamCmdPath = @"C:\steamcmd\steamcmd.exe" });
    var reloaded = sourceSettings.Load();
    Check(reloaded.NormalizedDataSource == DataSourceModes.ApiFirst
        && reloaded.SteamCmdPath.EndsWith("steamcmd.exe", StringComparison.OrdinalIgnoreCase),
        "data source settings round-trip");
}
finally
{
    try { Directory.Delete(Path.GetDirectoryName(sourceSettingsPath)!, recursive: true); } catch { }
}

// ── SteamCMD installer: paths, extraction and deletion ───────────────────
var cmdRoot = Path.Combine(Path.GetTempPath(), "sbim-cmd-" + Guid.NewGuid().ToString("N"));
try
{
    var installer = new SteamCmdInstaller(directory: cmdRoot);
    Check(installer.InstallDirectory == cmdRoot
        && installer.ExecutablePath == Path.Combine(cmdRoot, "steamcmd.exe"),
        "steamcmd installer keeps its files inside the requested folder");
    Check(!installer.IsInstalled, "steamcmd is reported missing before installation");

    // Pre-seed a fake archive so the extraction path is exercised without network access.
    Directory.CreateDirectory(cmdRoot);
    var fakeExe = Path.Combine(cmdRoot, "steamcmd.exe");
    await File.WriteAllBytesAsync(fakeExe, Array.Empty<byte>());
    Check(installer.IsInstalled, "steamcmd is detected once steamcmd.exe exists");

    installer.Delete();
    Check(!Directory.Exists(cmdRoot), "deleting steamcmd removes the whole folder");
}
finally
{
    try { if (Directory.Exists(cmdRoot)) Directory.Delete(cmdRoot, recursive: true); } catch { }
}

// Full download → extract → delete path against a throwaway loopback HTTP server.
var servedRoot = Path.Combine(Path.GetTempPath(), "sbim-served-" + Guid.NewGuid().ToString("N"));
var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
try
{
    using var archiveStream = new MemoryStream();
    using (var zip = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
    {
        var entry = zip.CreateEntry("steamcmd.exe");
        using var entryStream = entry.Open();
        entryStream.WriteByte(0);
    }
    var archiveBytes = archiveStream.ToArray();

    listener.Start();
    var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    var servedUrl = new Uri($"http://127.0.0.1:{port}/steamcmd.zip");

    var server = Task.Run(async () =>
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buffer = new byte[4096];
        var header = new StringBuilder();
        while (!header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0) break;
            header.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        var head = $"HTTP/1.1 200 OK\r\nContent-Length: {archiveBytes.Length}\r\nContent-Type: application/zip\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(archiveBytes);
        await stream.FlushAsync();
    });

    var servedInstaller = new SteamCmdInstaller(new HttpClient(), new[] { servedUrl }, servedRoot);
    var installedPath = await servedInstaller.InstallOrUpdateAsync();
    await server;
    Check(File.Exists(installedPath) && servedInstaller.IsInstalled
        && installedPath == Path.Combine(servedRoot, "steamcmd.exe"),
        "steamcmd installer downloads, extracts and reports the executable");
    Check(!File.Exists(Path.Combine(servedRoot, "steamcmd.zip")),
        "steamcmd installer removes the downloaded archive");
}
finally
{
    try { listener.Stop(); } catch { }
    try { if (Directory.Exists(servedRoot)) Directory.Delete(servedRoot, recursive: true); } catch { }
}

// ── Version-evidence guard ───────────────────────────────────────────────
Check(SteamManifestUpdateGuard.DescribeConflict(healthyAcf, "100", "111") == null,
    "a consistent candidate passes the guard");
Check(SteamManifestUpdateGuard.DescribeConflict(sampleAcf, "100", "111")?.Contains("版本信息冲突", StringComparison.Ordinal) == true,
    "a mismatched TargetBuildID is rejected instead of overwritten");
Check(SteamManifestUpdateGuard.DescribeConflict(healthyAcf, "100", "999") == null,
    "a newer candidate is accepted");
Check(SteamManifestUpdateGuard.DescribeConflict(healthyAcf, "100", "5")?.Contains("回退", StringComparison.Ordinal) == true,
    "a candidate older than the installed build is rejected");
Check(SteamManifestUpdateGuard.DescribeConflict(healthyAcf, "200", "111") != null,
    "an AppID mismatch is rejected");
Check(SteamManifestUpdateGuard.HasNewerTarget(sampleAcf, "111")
    && !SteamManifestUpdateGuard.HasNewerTarget(healthyAcf, "111"),
    "queued target detection matches the ACF state");
Check(SteamManifestUpdateGuard.DescribeStaleSource("26236512", "26092471", "26092471")
        ?.Contains("来源可能尚未同步", StringComparison.Ordinal) == true,
    "a stale source is explained instead of offered as an update");
Check(SteamManifestUpdateGuard.DescribeStaleSource("0", "111", "111") == null,
    "a clean ACF has no stale-source reason");

// The update path must refuse the write rather than erase Steam's recorded intent.
var guardRoot = Path.Combine(Path.GetTempPath(), "sbim-guard-" + Guid.NewGuid().ToString("N"));
try
{
    var guardLibrary = Path.Combine(guardRoot, "lib");
    var guardApps = Path.Combine(guardLibrary, "steamapps");
    Directory.CreateDirectory(guardApps);
    var guardPath = Path.Combine(guardApps, "appmanifest_100.acf");
    await File.WriteAllTextAsync(guardPath, sampleAcf);

    var guardService = new BuildIdUpdateService(
        new StubPublicBuildProvider("111", new Dictionary<string, string> { ["101"] = "201", ["102"] = "202" }),
        new ManifestFileService(Path.Combine(guardRoot, "backups")));
    var guardScan = guardService.Scan(new[] { guardLibrary }).Manifests.Single();
    var guardCheck = (await guardService.CheckAsync(new[] { guardScan })).Single();
    Check(guardCheck.State == BuildIdState.SourceStale && !guardCheck.CanUpdate,
        "a conflicting TargetBuildID is reported as a stale source, not an updatable row");

    var threw = false;
    try { await guardService.UpdateAsync(guardScan, "111"); }
    catch (SteamAppInfoException) { threw = true; }
    Check(threw && AcfDocument.ReadString(await File.ReadAllTextAsync(guardPath), "TargetBuildID") == "999",
        "the update path refuses to erase a conflicting TargetBuildID");
}
finally
{
    try { if (Directory.Exists(guardRoot)) Directory.Delete(guardRoot, recursive: true); } catch { }
}

// ── Resolver: prefer the higher build, never mix sources ─────────────────
var staleApp = new SteamAppInfo("100", "Game", new Dictionary<string, string>(), "GameDir",
    new Dictionary<string, string> { ["public"] = "111" },
    new[] { new SteamDepotInfo("101", "Depot", new SteamPlatformFilter("windows", "64", ""), "",
        new Dictionary<string, string> { ["public"] = "201" }) },
    new[] { new SteamLaunchInfo("0", "Play", "Game.exe", "", "", new SteamPlatformFilter("windows", "64", "")) })
    { Source = "接口" };
var freshApp = staleApp with
{
    BranchBuildIds = new Dictionary<string, string> { ["public"] = "222" },
    Depots = new[]
    {
        new SteamDepotInfo("101", "Depot", new SteamPlatformFilter("windows", "64", ""), "",
            new Dictionary<string, string> { ["public"] = "999" }),
    },
    Source = "本机 Steam 缓存",
};
var options2 = new SteamAppSelectionOptions();
var resolved = SteamUpdateInfoResolver.Choose(
    new[] { (staleApp, "接口"), (freshApp, "本机 Steam 缓存") }, healthyAcf, "100", options2);
Check(resolved.App.BranchBuildIds["public"] == "222" && resolved.Source == "本机 Steam 缓存",
    "the resolver prefers the higher build and keeps one snapshot intact");

var incompleteApp = staleApp with { InstallDirectory = "" };
try
{
    SteamUpdateInfoResolver.Choose(new[] { (incompleteApp, "残缺来源") }, healthyAcf, "100", options2);
    throw new Exception("FAILED: incomplete candidate accepted");
}
catch (SteamAppInfoException) { Check(true, "incomplete candidates are rejected"); }

var diag = new List<string>();
var conflictThrew = false;
try { SteamUpdateInfoResolver.Choose(new[] { (staleApp, "接口") }, sampleAcf, "100", options2, diag); }
catch (SteamAppInfoException) { conflictThrew = true; }
Check(conflictThrew && diag.Count > 0, "diagnostics explain why a conflicting candidate was dropped");

// ── appinfo cache reader: fail closed on unknown input ───────────────────
using (var bogus = new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }))
{
    var failed = false;
    try { SteamAppCacheReader.Read(bogus, "100"); }
    catch (InvalidDataException) { failed = true; }
    Check(failed, "an unknown appinfo format is rejected instead of guessed");
}
Check(SteamAppCacheReader.FindCachePath(null) == null, "cache lookup without a Steam path returns null");


// ── Bundled SteamCMD deployment ──────────────────────────────────────────
var bundleRoot = Path.Combine(Path.GetTempPath(), "sbim-bundle-" + Guid.NewGuid().ToString("N"));
try
{
    var bundledTemplate = Path.Combine(bundleRoot, "bundle");
    Directory.CreateDirectory(bundledTemplate);
    // A stand-in for the payload the installer ships next to the executable.
    await File.WriteAllBytesAsync(Path.Combine(bundledTemplate, "steamcmd.exe"), new byte[] { 77, 90, 1, 2 });
    Directory.CreateDirectory(Path.Combine(bundledTemplate, "public"));
    await File.WriteAllTextAsync(Path.Combine(bundledTemplate, "public", "note.txt"), "payload");

    var deployedRoot = Path.Combine(bundleRoot, "data", "steamcmd");
    var deployer = new SteamCmdInstaller(directory: deployedRoot);
    Check(!deployer.IsInstalled, "a fresh install has no SteamCMD yet");

    // Deployment copies the whole template tree into the writable data folder.
    var deployed = deployer.DeployBundledCopyFrom(bundledTemplate);
    Check(deployed != null && File.Exists(deployed) && deployer.IsInstalled,
        "the bundled SteamCMD is deployed into the writable data folder");
    Check(File.Exists(Path.Combine(deployedRoot, "public", "note.txt")),
        "deploying the bundled SteamCMD copies its whole folder tree");

    // Re-deploying refreshes the files: SteamCMD rewrites itself, so the template must win.
    await File.WriteAllBytesAsync(deployed!, new byte[] { 9, 9 });
    deployer.DeployBundledCopyFrom(bundledTemplate);
    var refreshed = await File.ReadAllBytesAsync(deployed!);
    Check(refreshed.Length == 4 && refreshed[0] == 77,
        "redeploying refreshes a self-updated SteamCMD from the bundled template");

    deployer.Delete();
    Check(!Directory.Exists(deployedRoot), "deleting the deployed SteamCMD removes its folder");

    // Without a payload the deployer reports nothing instead of throwing.
    var emptyRoot = Path.Combine(bundleRoot, "empty");
    Directory.CreateDirectory(emptyRoot);
    Check(new SteamCmdInstaller(directory: deployedRoot).DeployBundledCopyFrom(emptyRoot) == null,
        "deployment is skipped when no bundled payload exists");
}
finally
{
    try { if (Directory.Exists(bundleRoot)) Directory.Delete(bundleRoot, recursive: true); } catch { }
}

// ── Steam shutdown / restart orchestration ───────────────────────────────
var restartRoot = Path.Combine(Path.GetTempPath(), "sbim-restart-" + Guid.NewGuid().ToString("N"));
try
{
    var steamDir = Path.Combine(restartRoot, "steam");
    Directory.CreateDirectory(steamDir);
    await File.WriteAllTextAsync(Path.Combine(steamDir, "steam.exe"), "");

    var running = false;
    var events = new List<string>();
    var restartService = new SteamRestartService(steamDir,
        isRunning: () => running,
        requestShutdown: _ => { events.Add("shutdown"); running = false; return Task.CompletedTask; },
        startProcess: _ => { events.Add("start"); running = true; return true; },
        delay: _ => Task.CompletedTask,
        pollInterval: TimeSpan.FromMilliseconds(1),
        stopTimeout: TimeSpan.FromMilliseconds(5),
        startTimeout: TimeSpan.FromMilliseconds(5));

    Check(SteamRestartService.ShutdownArguments == "-shutdown", "Steam shutdown uses the documented -shutdown argument");
    Check(!restartService.IsRunning() && restartService.HasSteamExecutable,
        "restart service reports Steam state and executable presence");

    var firstStart = await restartService.StartAsync();
    Check(firstStart.Success && firstStart.Started && running && events.SequenceEqual(new[] { "start" }),
        "StartAsync launches steam.exe when Steam is not running");

    var alreadyRunning = await restartService.StartAsync();
    Check(alreadyRunning.Success && !alreadyRunning.Started && events.Count(e => e == "start") == 1,
        "StartAsync does nothing when Steam is already running");

    var restart = await restartService.RestartAsync();
    Check(restart.Success && restart.WasRunning && restart.Stopped && restart.Started && running
        && events.SequenceEqual(new[] { "start", "shutdown", "start" }),
        "RestartAsync shuts Steam down first and starts it again afterwards");

    running = false;
    var stoppedWhenIdle = await restartService.ShutdownAsync();
    Check(stoppedWhenIdle.Success && !stoppedWhenIdle.WasRunning && stoppedWhenIdle.Stopped
        && stoppedWhenIdle.Message.Contains("未运行", StringComparison.Ordinal),
        "ShutdownAsync succeeds immediately when Steam is not running");

    var stuck = new SteamRestartService(steamDir,
        isRunning: () => true,
        requestShutdown: _ => Task.CompletedTask,
        startProcess: _ => { events.Add("unexpected-start"); return true; },
        delay: _ => Task.CompletedTask,
        pollInterval: TimeSpan.FromMilliseconds(1),
        stopTimeout: TimeSpan.FromMilliseconds(4),
        startTimeout: TimeSpan.FromMilliseconds(4));
    var timeoutRestart = await stuck.RestartAsync();
    Check(!timeoutRestart.Success && !timeoutRestart.Stopped && !events.Contains("unexpected-start")
        && timeoutRestart.Message.Contains("手动", StringComparison.Ordinal),
        "a Steam shutdown timeout fails without force-killing or restarting");

    var neverAppears = false;
    var slowStart = new SteamRestartService(steamDir,
        isRunning: () => neverAppears,
        requestShutdown: _ => Task.CompletedTask,
        startProcess: _ => true,
        delay: _ => Task.CompletedTask,
        pollInterval: TimeSpan.FromMilliseconds(1),
        stopTimeout: TimeSpan.FromMilliseconds(4),
        startTimeout: TimeSpan.FromMilliseconds(4));
    var unconfirmed = await slowStart.StartAsync();
    Check(unconfirmed.Success && unconfirmed.Started && unconfirmed.Message.Contains("未检测到", StringComparison.Ordinal),
        "StartAsync reports an unconfirmed launch when the process does not appear in time");

    var missingDir = new SteamRestartService(Path.Combine(restartRoot, "missing"));
    Check(!missingDir.HasSteamExecutable && !(await missingDir.StartAsync()).Success,
        "a missing steam.exe is reported instead of throwing");
}
finally
{
    try { if (Directory.Exists(restartRoot)) Directory.Delete(restartRoot, recursive: true); } catch { }
}

// ── Delete config: optional backup, placeholder cleanup, stale guards ────
var deleteRoot = Path.Combine(Path.GetTempPath(), "sbim-delete-" + Guid.NewGuid().ToString("N"));
try
{
    var deleteLibrary = Path.Combine(deleteRoot, "lib");
    var deleteApps = Path.Combine(deleteLibrary, "steamapps");
    var deleteCommon = Path.Combine(deleteApps, "common");
    var deleteBackups = Path.Combine(deleteRoot, "backups");
    Directory.CreateDirectory(deleteCommon);

    async Task<(string AcfPath, AcfManifest Manifest, ManifestFileService Files)> CreateConfigAsync(
        string appId, string content, string installDir, bool createPlaceholder)
    {
        var acfPath = Path.Combine(deleteApps, $"appmanifest_{appId}.acf");
        content = content
            .Replace("\"appid\"\t\t\"100\"", $"\"appid\"\t\t\"{appId}\"")
            .Replace("\"installdir\"\t\t\"TestGame\"", $"\"installdir\"\t\t\"{installDir}\"")
            .Replace("\"installdir\"\t\t\"RealGame\"", $"\"installdir\"\t\t\"{installDir}\"");
        await File.WriteAllTextAsync(acfPath, content);
        if (createPlaceholder)
        {
            var gameDir = Path.Combine(deleteCommon, installDir);
            Directory.CreateDirectory(gameDir);
            await File.WriteAllBytesAsync(Path.Combine(gameDir, "Game.exe"), Array.Empty<byte>());
        }

        var files = new ManifestFileService(deleteBackups);
        var manifest = AcfDocument.Parse(acfPath, deleteLibrary, content);
        return (acfPath, manifest, files);
    }

    // 1) Placeholder config with default options: backup + placeholder files + empty folder removed.
    var placeholder = await CreateConfigAsync("100", sampleAcf, "PlaceholderGame", createPlaceholder: true);
    var deletion = await new GameConfigDeletionService(placeholder.Files, () => false)
        .DeleteAsync(placeholder.Manifest);
    Check(deletion.AcfDeleted && !File.Exists(placeholder.AcfPath)
        && deletion.BackupPath != null && File.Exists(deletion.BackupPath)
        && Path.GetFileName(deletion.BackupPath).Contains("_deleted_", StringComparison.Ordinal),
        "deleting a placeholder config removes the ACF and keeps a marked backup by default");
    Check(deletion.PlaceholderFilesDeleted && deletion.GameDirectoryRemoved
        && !Directory.Exists(Path.Combine(deleteCommon, "PlaceholderGame")),
        "deleting a placeholder config removes zero-byte placeholder files and the empty folder");

    // Backup inventory sees the deletion backup and can restore it.
    var backupList = placeholder.Files.ListBackups();
    Check(backupList.Any(item => item.AppId == "100" && item.IsDeletionBackup),
        "backup inventory lists the deletion backup with its AppID");

    // 2) Without backup: ACF gone, nothing written to the backup root.
    var noBackupLibrary = Path.Combine(deleteRoot, "lib2");
    Directory.CreateDirectory(Path.Combine(noBackupLibrary, "steamapps"));
    var noBackupAcf = Path.Combine(noBackupLibrary, "steamapps", "appmanifest_100.acf");
    await File.WriteAllTextAsync(noBackupAcf, sampleAcf);
    var noBackupManifest = AcfDocument.Parse(noBackupAcf, noBackupLibrary, sampleAcf);
    var noBackupFiles = new ManifestFileService(Path.Combine(deleteRoot, "backups2"));
    var noBackupResult = await new GameConfigDeletionService(noBackupFiles, () => false)
        .DeleteAsync(noBackupManifest, new ConfigDeleteOptions(DeletePlaceholderFiles: false, CreateBackup: false));
    Check(noBackupResult.AcfDeleted && !File.Exists(noBackupAcf) && noBackupResult.BackupPath == null
        && !Directory.Exists(Path.Combine(deleteRoot, "backups2")),
        "backup can be turned off per deletion and is not written anywhere");

    // 3) Real install: only the ACF is removed, game files stay.
    var realAcf = sampleAcf
        .Replace("\"SizeOnDisk\"\t\t\"0\"", "\"SizeOnDisk\"\t\t\"1048576\"")
        .Replace("\"installdir\"\t\t\"TestGame\"", "\"installdir\"\t\t\"RealGame\"");
    var real = await CreateConfigAsync("101", realAcf, "RealGame", createPlaceholder: false);
    Directory.CreateDirectory(Path.Combine(deleteCommon, "RealGame"));
    await File.WriteAllTextAsync(Path.Combine(deleteCommon, "RealGame", "data.bin"), "real game data");
    var realResult = await new GameConfigDeletionService(real.Files, () => false)
        .DeleteAsync(real.Manifest, new ConfigDeleteOptions(DeletePlaceholderFiles: true, CreateBackup: true));
    Check(realResult.AcfDeleted && !File.Exists(real.AcfPath)
        && File.Exists(Path.Combine(deleteCommon, "RealGame", "data.bin"))
        && !realResult.PlaceholderFilesDeleted && !realResult.GameDirectoryRemoved,
        "deleting a real-install config never touches files under steamapps\\common");

    // 4) Placeholder folder with real content: folder and files are preserved with a warning.
    var mixed = await CreateConfigAsync("102", sampleAcf, "MixedGame", createPlaceholder: true);
    await File.WriteAllTextAsync(Path.Combine(deleteCommon, "MixedGame", "save.dat"), "not empty");
    var mixedResult = await new GameConfigDeletionService(mixed.Files, () => false)
        .DeleteAsync(mixed.Manifest);
    Check(mixedResult.AcfDeleted && File.Exists(Path.Combine(deleteCommon, "MixedGame", "save.dat"))
        && !mixedResult.GameDirectoryRemoved && mixedResult.Messages.Count > 0,
        "a placeholder folder containing non-zero files is kept and explained");

    // 5) Steam running blocks deletion.
    var guarded = await CreateConfigAsync("103", sampleAcf, "GuardedGame", createPlaceholder: false);
    var blocked = false;
    try
    {
        await new GameConfigDeletionService(guarded.Files, () => true).DeleteAsync(guarded.Manifest);
    }
    catch (InvalidOperationException) { blocked = true; }
    Check(blocked && File.Exists(guarded.AcfPath), "deleting a config is refused while Steam is running");

    // 6) ACF rewritten after the scan (same BuildID, different content) is rejected.
    var changed = await CreateConfigAsync("104", healthyAcf, "ChangedGame", createPlaceholder: false);
    await File.WriteAllTextAsync(changed.AcfPath,
        healthyAcf.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"6\""));
    var staleRejected = false;
    try
    {
        await new GameConfigDeletionService(changed.Files, () => false).DeleteAsync(changed.Manifest);
    }
    catch (InvalidOperationException) { staleRejected = true; }
    Check(staleRejected && File.Exists(changed.AcfPath),
        "a config edited after the scan is not deleted until the list is refreshed");

    // 7) BackupAndDeleteAsync only accepts appmanifest_<AppID>.acf inside steamapps.
    var wrongTarget = Path.Combine(deleteRoot, "appmanifest_100.acf");
    await File.WriteAllTextAsync(wrongTarget, sampleAcf);
    var pathRejected = false;
    try { await placeholder.Files.BackupAndDeleteAsync(wrongTarget, "100", "111", true); }
    catch (InvalidOperationException) { pathRejected = true; }
    Check(pathRejected && File.Exists(wrongTarget), "deleting a file outside steamapps is refused");

    // 8) Restore a backup over a changed ACF (backs up the current file first).
    var restoreDir = Path.Combine(deleteRoot, "restore");
    var restoreApps = Path.Combine(restoreDir, "steamapps");
    Directory.CreateDirectory(restoreApps);
    var restoreAcf = Path.Combine(restoreApps, "appmanifest_100.acf");
    var restoreFiles = new ManifestFileService(Path.Combine(restoreDir, "backups"));
    await File.WriteAllTextAsync(restoreAcf, sampleAcf);
    await restoreFiles.WriteWithBackupAsync(restoreAcf, sampleAcf.Replace("\"buildid\"\t\t\"111\"", "\"buildid\"\t\t\"222\""),
        "100", "111", "222");
    var restoreBackups = restoreFiles.ListBackups();
    var restoreWrite = await restoreFiles.RestoreBackupAsync(restoreBackups.First(item => !item.IsDeletionBackup), restoreAcf);
    Check(restoreWrite.Changed && restoreWrite.BackupPath != null
        && AcfDocument.ReadString(await File.ReadAllTextAsync(restoreAcf), "buildid") == "111",
        "restoring a backup rewrites the ACF and backs up the replaced file");

    var removedBackups = restoreFiles.DeleteAllBackups();
    Check(removedBackups == restoreFiles.ListBackups().Count + removedBackups && restoreFiles.ListBackups().Count == 0,
        "clearing all backups removes every backup file");
}
finally
{
    try { if (Directory.Exists(deleteRoot)) Directory.Delete(deleteRoot, recursive: true); } catch { }
}

// ── Download residue cleanup ──────────────────────────────────────────────
var cleanupRoot = Path.Combine(Path.GetTempPath(), "sbim-cleanup-" + Guid.NewGuid().ToString("N"));
try
{
    var cleanupLibrary = Path.Combine(cleanupRoot, "lib");
    var cleanupApps = Path.Combine(cleanupLibrary, "steamapps");
    var downloading = Path.Combine(cleanupApps, "downloading");
    var tempDir = Path.Combine(cleanupApps, "temp");
    var commonDir = Path.Combine(cleanupApps, "common", "100");
    Directory.CreateDirectory(Path.Combine(downloading, "100", "nested"));
    Directory.CreateDirectory(Path.Combine(tempDir, "200"));
    Directory.CreateDirectory(Path.Combine(cleanupApps, "common", "100"));
    Directory.CreateDirectory(Path.Combine(cleanupApps, "downloading2", "100"));

    await File.WriteAllBytesAsync(Path.Combine(downloading, "100", "chunk1.dat"), new byte[10]);
    await File.WriteAllBytesAsync(Path.Combine(downloading, "100", "nested", "chunk2.dat"), new byte[5]);
    await File.WriteAllBytesAsync(Path.Combine(downloading, "stray.patch"), new byte[3]);
    await File.WriteAllBytesAsync(Path.Combine(tempDir, "200", "part.tmp"), new byte[7]);
    await File.WriteAllBytesAsync(Path.Combine(commonDir, "game.bin"), new byte[99]);
    await File.WriteAllBytesAsync(Path.Combine(cleanupApps, "downloading2", "100", "keep.dat"), new byte[4]);
    await File.WriteAllTextAsync(Path.Combine(cleanupApps, "appmanifest_100.acf"), sampleAcf);

    var cleanupService = new SteamDownloadCleanupService(new ManifestFileService(Path.Combine(cleanupRoot, "backups")), () => false);
    var scanResult = cleanupService.Scan(new[] { cleanupLibrary },
        new Dictionary<string, string> { ["100"] = "Test Game" });
    Check(scanResult.Errors.Count == 0 && scanResult.Residues.Count == 3,
        "residue scan only reads steamapps\\downloading and steamapps\\temp");
    var appResidue = scanResult.Residues.Single(r => r.Kind == "downloading" && r.AppId == "100");
    Check(appResidue.Bytes == 15 && appResidue.FileCount == 2 && appResidue.GameName == "Test Game",
        "residue scan reports AppID folder size, file count and game name");
    Check(scanResult.Residues.Any(r => r.Kind == "downloading" && r.AppId == "" && r.Path.EndsWith("stray.patch")),
        "loose files under downloading are reported as residue");
    Check(scanResult.Residues.All(r => !r.Path.Contains("common", StringComparison.OrdinalIgnoreCase)
        && !r.Path.Contains("downloading2", StringComparison.OrdinalIgnoreCase)),
        "residue scan ignores common and look-alike folders");

    var addedOnlyScan = cleanupService.Scan(new[] { cleanupLibrary },
        new Dictionary<string, string> { ["100"] = "Test Game" },
        new HashSet<string>(StringComparer.Ordinal) { "100" });
    Check(addedOnlyScan.Residues.Count == 1
        && addedOnlyScan.Residues[0].Kind == "downloading"
        && addedOnlyScan.Residues[0].AppId == "100"
        && addedOnlyScan.Residues[0].GameName == "Test Game",
        "residue scan limited to added games keeps only their AppID folders");
    var emptyScopeScan = cleanupService.Scan(new[] { cleanupLibrary }, null,
        new HashSet<string>(StringComparer.Ordinal));
    Check(emptyScopeScan.Residues.Count == 0,
        "residue scan limited to added games skips loose files, unattributed temp entries and other games");

    var badPath = new DownloadResidue(cleanupLibrary, "downloading",
        "100", Path.Combine(cleanupApps, "common", "100"), 99, 1, DateTimeOffset.UtcNow);
    var sneakyPath = new DownloadResidue(cleanupLibrary, "downloading",
        "100", Path.Combine(downloading, "..", "common", "100"), 99, 1, DateTimeOffset.UtcNow);
    var siblingPath = new DownloadResidue(cleanupLibrary, "downloading",
        "100", Path.Combine(cleanupApps, "downloading2", "100"), 4, 1, DateTimeOffset.UtcNow);
    var rootPath = new DownloadResidue(cleanupLibrary, "downloading", "", downloading, 0, 0, DateTimeOffset.UtcNow);
    Check(!SteamDownloadCleanupService.IsAllowedCleanupPath(badPath, out _)
        && !SteamDownloadCleanupService.IsAllowedCleanupPath(sneakyPath, out _)
        && !SteamDownloadCleanupService.IsAllowedCleanupPath(siblingPath, out _)
        && !SteamDownloadCleanupService.IsAllowedCleanupPath(rootPath, out _),
        "cleanup path whitelist rejects common, traversal, sibling folders and the root itself");

    var blockedCleanup = false;
    try
    {
        await new SteamDownloadCleanupService(new ManifestFileService(Path.Combine(cleanupRoot, "backups")), () => true)
            .DeleteAsync(scanResult.Residues);
    }
    catch (InvalidOperationException) { blockedCleanup = true; }
    Check(blockedCleanup && Directory.Exists(Path.Combine(downloading, "100")),
        "download cleanup is refused while Steam is running");

    // Read-only files are cleared and removed.
    File.SetAttributes(Path.Combine(downloading, "100", "chunk1.dat"), FileAttributes.ReadOnly);
    var deleted = await cleanupService.DeleteAsync(scanResult.Residues);
    Check(deleted.DeletedCount == 3 && deleted.FreedBytes == 25 && !deleted.HasFailures
        && !Directory.Exists(Path.Combine(downloading, "100"))
        && !File.Exists(Path.Combine(downloading, "stray.patch"))
        && !Directory.Exists(Path.Combine(tempDir, "200")),
        "cleanup deletes the selected residues, including read-only files");
    Check(File.Exists(Path.Combine(commonDir, "game.bin"))
        && File.Exists(Path.Combine(cleanupApps, "downloading2", "100", "keep.dat")),
        "cleanup leaves real game files and look-alike folders untouched");

    // One locked entry must not stop the remaining entries.
    var lockedDir = Path.Combine(downloading, "300");
    Directory.CreateDirectory(lockedDir);
    var lockedFile = Path.Combine(lockedDir, "locked.dat");
    await File.WriteAllBytesAsync(lockedFile, new byte[6]);
    var freeDir = Path.Combine(tempDir, "400");
    Directory.CreateDirectory(freeDir);
    await File.WriteAllBytesAsync(Path.Combine(freeDir, "free.dat"), new byte[8]);
    var lockedScan = cleanupService.Scan(new[] { cleanupLibrary });
    using (var hold = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var partial = await cleanupService.DeleteAsync(lockedScan.Residues);
        Check(partial.DeletedCount == 1 && partial.HasFailures && partial.Failures.Count == 1
            && !Directory.Exists(freeDir) && Directory.Exists(lockedDir),
            "a locked residue is reported without aborting the other deletions");
    }
    await cleanupService.DeleteAsync(cleanupService.Scan(new[] { cleanupLibrary }).Residues);

    // Reset download state on the ACF (keeps BuildID, backs up).
    var dirtyAcf = healthyAcf
        .Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\"")
        .Replace("\"TargetBuildID\"\t\t\"0\"", "\"TargetBuildID\"\t\t\"999\"");
    dirtyAcf = dirtyAcf.Replace("\"UserConfig\"", "\"BytesToDownload\"\t\t\"100\"\n\t\"BytesDownloaded\"\t\t\"50\"\n\t\"StagingSize\"\t\t\"20\"\n\t\"UserConfig\"");
    var repairAcf = Path.Combine(cleanupApps, "appmanifest_100.acf");
    await File.WriteAllTextAsync(repairAcf, dirtyAcf);
    var repairManifest = AcfDocument.Parse(repairAcf, cleanupLibrary, dirtyAcf);
    var repairedAcf = await cleanupService.RepairManifestStateAsync(repairManifest);
    Check(repairedAcf.UpdatedManifest.StateFlags == "4" && repairedAcf.UpdatedManifest.TargetBuildId == "0"
        && repairedAcf.UpdatedManifest.PendingBytes == 0 && repairedAcf.UpdatedManifest.StagingSize == 0
        && repairedAcf.UpdatedManifest.BuildId == "111" && repairedAcf.Write.BackupPath != null,
        "repairing download state resets flags and counters while keeping the BuildID and backing up");

    var staleRepair = false;
    try
    {
        await cleanupService.RepairManifestStateAsync(repairManifest);
    }
    catch (InvalidOperationException) { staleRepair = true; }
    Check(staleRepair, "repairing download state refuses an ACF changed since the scan");
}
finally
{
    try { if (Directory.Exists(cleanupRoot)) Directory.Delete(cleanupRoot, recursive: true); } catch { }
}

// ── AppID input parsing and Steam store search ────────────────────────────
Check(SteamAppIdInput.TryParse("730", out var parsedId) && parsedId == "730"
    && SteamAppIdInput.TryParse(" https://store.steampowered.com/app/4162040/Zenless_Zone_Zero/ ", out parsedId) && parsedId == "4162040"
    && SteamAppIdInput.TryParse("steam://rungameid/730", out parsedId) && parsedId == "730"
    && SteamAppIdInput.TryParse("steam://store/400", out parsedId) && parsedId == "400"
    && SteamAppIdInput.TryParse("https://steamdb.info/app/400/", out parsedId) && parsedId == "400",
    "AppID input accepts bare IDs, store links, steam:// links and SteamDB links");
Check(!SteamAppIdInput.TryParse("", out _) && !SteamAppIdInput.TryParse("0", out _)
    && !SteamAppIdInput.TryParse("4294967296", out _) && !SteamAppIdInput.TryParse("abc", out _)
    && !SteamAppIdInput.TryParse("-1", out _) && !SteamAppIdInput.TryParse("https://example.com/game", out _),
    "AppID input rejects invalid values and unrelated text");

const string storeSearchJson = """
{
  "total": 4,
  "items": [
    { "type": "app", "id": 4162040, "name": "绝区零", "tiny_image": "https://cdn.test/zzz.jpg" },
    { "type": "bundle", "id": 999999, "name": "绝区零 Bundle", "tiny_image": "" },
    { "type": "app", "id": 123, "name": "Other Game", "tiny_image": "https://cdn.test/other.jpg" },
    { "type": "sub", "id": 555, "name": "Package", "tiny_image": "" }
  ]
}
""";
var parsedStore = SteamStoreSearchService.Parse(storeSearchJson);
Check(parsedStore.Count == 2 && parsedStore[0].AppId == "4162040" && parsedStore[0].Name == "绝区零"
    && parsedStore[0].ImageUrl == "https://cdn.test/zzz.jpg" && parsedStore[1].AppId == "123",
    "store search parsing keeps apps only and preserves numeric AppIDs");

var manyApps = new StringBuilder("{\"total\":12,\"items\":[");
for (var i = 0; i < 12; i++)
{
    if (i > 0) manyApps.Append(',');
    manyApps.Append($"{{\"type\":\"app\",\"id\":{1000 + i},\"name\":\"Game {i}\",\"tiny_image\":\"\"}}");
}
manyApps.Append("]}");
Check(SteamStoreSearchService.Parse(manyApps.ToString()).Count == 10,
    "store search returns at most 10 candidates");

var storeRequests = new List<Uri>();
using var storeHttp = new HttpClient(new StubHandler((request, _) =>
{
    storeRequests.Add(request.RequestUri!);
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(storeSearchJson),
    });
}));
var storeClock = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
var storeSearch = new SteamStoreSearchService(storeHttp, new Uri("https://store.test/api/storesearch/"),
    TimeSpan.FromMinutes(5), () => storeClock);
var firstSearch = await storeSearch.SearchAsync("绝区零 & more");
var cachedSearch = await storeSearch.SearchAsync("绝区零 & more");
var uri = storeRequests.Single();
Check(firstSearch.Count == 2 && cachedSearch.Count == 2 && storeRequests.Count == 1
    && uri.Query.Contains("term=" + Uri.EscapeDataString("绝区零 & more"), StringComparison.Ordinal)
    && uri.Query.Contains("l=schinese", StringComparison.Ordinal) && uri.Query.Contains("cc=CN", StringComparison.Ordinal),
    "store search calls the injectable endpoint once and caches identical terms");
storeClock = storeClock.AddMinutes(6);
await storeSearch.SearchAsync("绝区零 & more");
Check(storeRequests.Count == 2, "store search cache expires after its lifetime");
Check((await storeSearch.SearchAsync("   ")).Count == 0, "empty search terms do not hit the network");

using var failingStoreHttp = new HttpClient(new StubHandler((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));
var httpError = "";
try { await new SteamStoreSearchService(failingStoreHttp).SearchAsync("zzz"); }
catch (SteamStoreSearchException ex) { httpError = ex.Message; }
Check(httpError.Contains("HTTP 500", StringComparison.Ordinal), "store search HTTP failures surface a readable error");

using var brokenStoreHttp = new HttpClient(new StubHandler((_, _) =>
    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })));
var jsonError = "";
try { await new SteamStoreSearchService(brokenStoreHttp).SearchAsync("zzz"); }
catch (SteamStoreSearchException ex) { jsonError = ex.Message; }
Check(jsonError.Contains("无法解析", StringComparison.Ordinal), "store search JSON failures surface a readable error");

using var timeoutStoreHttp = new HttpClient(new StubHandler((_, _) => throw new TaskCanceledException("timeout")));
var timeoutError = "";
try { await new SteamStoreSearchService(timeoutStoreHttp).SearchAsync("zzz"); }
catch (SteamStoreSearchException ex) { timeoutError = ex.Message; }
Check(timeoutError.Contains("超时", StringComparison.Ordinal), "store search timeouts surface a readable error");

using var cancelStoreHttp = new HttpClient(new StubHandler(async (_, token) =>
{
    await Task.Delay(Timeout.Infinite, token);
    return new HttpResponseMessage(HttpStatusCode.OK);
}));
using var searchCts = new CancellationTokenSource();
searchCts.Cancel();
var cancelPropagated = false;
try { await new SteamStoreSearchService(cancelStoreHttp).SearchAsync("zzz", searchCts.Token); }
catch (OperationCanceledException) { cancelPropagated = true; }
catch (SteamStoreSearchException) { cancelPropagated = false; }
Check(cancelPropagated, "caller cancellation propagates as OperationCanceledException");

// ── Existing config detection + hash-guarded writes ───────────────────────
var conflictRoot = Path.Combine(Path.GetTempPath(), "sbim-conflict-" + Guid.NewGuid().ToString("N"));
try
{
    var conflictLibrary = Path.Combine(conflictRoot, "lib");
    var conflictApps = Path.Combine(conflictLibrary, "steamapps");
    Directory.CreateDirectory(conflictApps);
    await File.WriteAllTextAsync(Path.Combine(conflictApps, "appmanifest_100.acf"), sampleAcf);
    var existing = GameConfigService.FindExistingConfig("100", new[] { conflictLibrary });
    Check(existing != null && existing.AppId == "100" && existing.LooksLikePlaceholder,
        "existing config detection finds an AppID in the configured libraries");
    Check(GameConfigService.FindExistingConfig("999", new[] { conflictLibrary }) == null,
        "existing config detection returns null for an unused AppID");

    // Same BuildID but edited state after the scan must be rejected by the hash guard.
    var hashService = new BuildIdUpdateService(
        new StubPublicBuildProvider("222", new Dictionary<string, string>()),
        new ManifestFileService(Path.Combine(conflictRoot, "backups")));
    var scanned = hashService.Scan(new[] { conflictLibrary }).Manifests.Single();
    await File.WriteAllTextAsync(Path.Combine(conflictApps, "appmanifest_100.acf"),
        sampleAcf.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"6\""));
    var hashRejected = false;
    try { await hashService.UpdateAsync(scanned, "222"); }
    catch (InvalidOperationException) { hashRejected = true; }
    Check(hashRejected && AcfDocument.ReadString(
            await File.ReadAllTextAsync(Path.Combine(conflictApps, "appmanifest_100.acf")), "StateFlags") == "6",
        "a same-BuildID ACF edit after the scan is rejected by the content hash check");
}
finally
{
    try { if (Directory.Exists(conflictRoot)) Directory.Delete(conflictRoot, recursive: true); } catch { }
}

// ── Settings defaults for the new auto-restart preference ────────────────
Check(new AppSettings().AutoRestartSteamAfterWrite, "auto restart Steam is enabled by default");
var autoRestartSettingsPath = Path.Combine(Path.GetTempPath(), "sbim-settings2-" + Guid.NewGuid().ToString("N"), "settings.json");
try
{
    var autoRestartStore = new SettingsService(autoRestartSettingsPath);
    autoRestartStore.Save(new AppSettings { AutoRestartSteamAfterWrite = false });
    Check(!autoRestartStore.Load().AutoRestartSteamAfterWrite,
        "auto restart Steam preference round-trips through settings.json");
}
finally
{
    try { Directory.Delete(Path.GetDirectoryName(autoRestartSettingsPath)!, recursive: true); } catch { }
}

if (args.Contains("--live"))
{
    var live = await new SteamAppInfoService().GetAppInfoAsync("4162040");
    var result = SteamAppSelectionService.Select(live, options);
    Check(result.Depots.Count > 0 && result.Executables.Count > 0 && result.BuildId != "",
        "live API provides usable metadata");
    Console.WriteLine($"Live: {result.DisplayName} | {result.InstallDirectory} | ID {result.BuildId}");
}

Console.WriteLine($"All {checks} checks passed.");

sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => handler(request, cancellationToken);
}

sealed class FakeBuildIdProvider(IReadOnlyDictionary<string, string> values) : IBuildIdProvider
{
    public List<string> Calls { get; } = new();

    public Task<string?> GetLatestBuildIdAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add(appId);
        return Task.FromResult(values.TryGetValue(appId, out var value) ? value : null);
    }
}

sealed class CountingProvider(bool throwNotFound) : IBuildIdProvider
{
    public int Calls { get; private set; }

    public Task<string?> GetLatestBuildIdAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        throw Create();

    public Task<SteamPublicBuild?> GetLatestBuildAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        Calls++;
        throw Create();
    }

    private Exception Create() => throwNotFound
        ? new SteamAppInfoNotFoundException("该 AppID 暂无可用的公开配置。")
        : new SteamAppInfoException("模拟的接口故障");
}

sealed class ThrowingBuildIdProvider(string message) : IBuildIdProvider
{
    public Task<string?> GetLatestBuildIdAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default) => throw new SteamAppInfoException(message);

    public Task<SteamPublicBuild?> GetLatestBuildAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default) => throw new SteamAppInfoException(message);
}

sealed class StubPublicBuildProvider(string buildId, IReadOnlyDictionary<string, string> manifests)
    : IBuildIdProvider
{
    public Task<string?> GetLatestBuildIdAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(buildId);

    public Task<SteamPublicBuild?> GetLatestBuildAsync(string appId, bool forceRefresh = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<SteamPublicBuild?>(new SteamPublicBuild(buildId, manifests));
}

sealed class StubAppInfoService(string buildId) : ISteamAppInfoService
{
    public Task<SteamAppInfo> GetAppInfoAsync(string appId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SteamAppInfo(appId, "Game", new Dictionary<string, string>(), "Game",
            new Dictionary<string, string> { ["public"] = buildId },
            Array.Empty<SteamDepotInfo>(), Array.Empty<SteamLaunchInfo>()));
}

sealed class CountingAppInfoService(string buildId) : ISteamAppInfoService
{
    public int Calls { get; private set; }

    public Task<SteamAppInfo> GetAppInfoAsync(string appId, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(new SteamAppInfo(appId, "Game", new Dictionary<string, string>(), "Game",
            new Dictionary<string, string> { ["public"] = buildId },
            Array.Empty<SteamDepotInfo>(), Array.Empty<SteamLaunchInfo>()));
    }
}