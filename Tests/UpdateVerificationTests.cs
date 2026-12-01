using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CryoTray.Services;

namespace CryoTray.Tests
{
    public static class UpdateVerificationTests
    {
        public static int RunAll()
        {
            Console.WriteLine("==================================================");
            Console.WriteLine("      CryoTray Update Verification Tests          ");
            Console.WriteLine("==================================================");

            bool allPassed = true;
            allPassed &= TestVersionComparison();
            allPassed &= TestChecksumFileParsing();
            allPassed &= TestAssetSelectionAndUninstallerRejection();
            allPassed &= TestManifestAndRelativePathValidation();
            allPassed &= TestStatusService();
            allPassed &= TestCompletionState();
            allPassed &= TestRollbackHashVerification();
            allPassed &= TestRollbackDeletion();
            allPassed &= TestDownloadCacheClear();
            allPassed &= TestDeveloperModeMarker();
            allPassed &= TestProtectedStorageAcl();
            allPassed &= TestUntrustedRollbackRootIsRejected();
            allPassed &= TestApplicationDirectoryProtection();
            allPassed &= TestInstallationClassification();
            allPassed &= FollowUpVerificationTests.RunUpdateFollowUpChecks();

            Console.WriteLine("==================================================");
            Console.WriteLine(allPassed
                ? ">>> ALL UPDATE VERIFICATION TESTS PASSED! <<<"
                : ">>> SOME UPDATE VERIFICATION TESTS FAILED! <<<");
            return allPassed ? 0 : 1;
        }

        internal static bool RunNonElevatedChecks()
        {
            bool allPassed = true;
            allPassed &= TestVersionComparison();
            allPassed &= TestChecksumFileParsing();
            allPassed &= TestAssetSelectionAndUninstallerRejection();
            allPassed &= TestManifestAndRelativePathValidation();
            allPassed &= FollowUpVerificationTests.RunUpdateFollowUpChecks();
            return allPassed;
        }

        private static bool TestVersionComparison()
        {
            Console.Write("[TEST] Update version comparison... ");
            try
            {
                Assert(UpdateService.IsNewer("0.0.101", "0.0.100"));
                Assert(UpdateService.IsNewer("v0.0.101", "0.0.100"));
                Assert(!UpdateService.IsNewer("0.0.100", "0.0.100"));
                Assert(!UpdateService.IsNewer("0.0.99", "0.0.100"));
                Assert(!UpdateService.IsNewer("not-a-version", "0.0.100"));
                Assert(!UpdateService.IsNewer("v1.2.3.4", "0.0.100"));
                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
        }

        private static bool TestChecksumFileParsing()
        {
            Console.Write("[TEST] Checksum file parsing... ");
            try
            {
                string hashA = new string('a', 64);
                string hashB = new string('b', 64);
                string multiLine = $"{hashA}  CryoTray-Setup-0.0.104.exe\n{hashB} *CryoTray-Update-0.0.104-win-x64.zip\n";

                Assert(UpdateService.ParseExpectedSha256(multiLine, "CryoTray-Update-0.0.104-win-x64.zip") == hashB);
                Assert(UpdateService.ParseExpectedSha256(multiLine, "CryoTray-Setup-0.0.104.exe") == hashA);
                Assert(UpdateService.ParseExpectedSha256(multiLine, "Other.zip") == null);
                Assert(UpdateService.ParseExpectedSha256(hashA.ToUpperInvariant(), "Any.zip") == hashA);
                Assert(UpdateService.ParseExpectedSha256("not-a-hash", "Any.zip") == null);

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
        }

        private static bool TestAssetSelectionAndUninstallerRejection()
        {
            Console.Write("[TEST] Release asset selection & uninstaller rejection... ");
            try
            {
                const string json = """
                {
                  "assets": [
                    { "name": "CryoTray-Uninstaller-0.0.104.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Uninstaller-0.0.104.exe" },
                    { "name": "CryoTray-Setup-0.0.104.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Setup-0.0.104.exe" },
                    { "name": "CryoTray-0.0.104-win-x64.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-0.0.104-win-x64.zip" },
                    { "name": "CryoTray-Update-0.0.104-win-x64.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Update-0.0.104-win-x64.zip" }
                  ]
                }
                """;
                using var doc = JsonDocument.Parse(json);

                var installedAsset = UpdateService.SelectAsset(doc.RootElement, installed: true, isSelfContained: true);
                Assert(installedAsset != null);
                Assert(installedAsset!.Kind == UpdateAssetKind.Installer);
                Assert(installedAsset.Name == "CryoTray-Setup-0.0.104.exe");

                var portableAsset = UpdateService.SelectAsset(doc.RootElement, installed: false, isSelfContained: true);
                Assert(portableAsset != null);
                Assert(portableAsset!.Kind == UpdateAssetKind.Archive);
                Assert(portableAsset.Name == "CryoTray-Update-0.0.104-win-x64.zip");

                const string dualJson = """
                {
                  "assets": [
                    { "name": "CryoTray-Lite-Setup-0.0.104.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Lite-Setup-0.0.104.exe" },
                    { "name": "CryoTray-Setup-0.0.104.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Setup-0.0.104.exe" },
                    { "name": "CryoTray-Lite-0.0.104-win-x64.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Lite-0.0.104-win-x64.zip" },
                    { "name": "CryoTray-Update-0.0.104-win-x64.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Update-0.0.104-win-x64.zip" },
                    { "name": "CryoTray-0.0.104-win-x64.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-0.0.104-win-x64.zip" }
                  ]
                }
                """;
                using var dualDoc = JsonDocument.Parse(dualJson);
                Assert(UpdateService.SelectAsset(dualDoc.RootElement, installed: true, isSelfContained: false)?.Name == "CryoTray-Lite-Setup-0.0.104.exe");
                Assert(UpdateService.SelectAsset(dualDoc.RootElement, installed: true, isSelfContained: true)?.Name == "CryoTray-Setup-0.0.104.exe");
                Assert(UpdateService.SelectAsset(dualDoc.RootElement, installed: false, isSelfContained: false)?.Name == "CryoTray-Lite-0.0.104-win-x64.zip");
                Assert(UpdateService.SelectAsset(dualDoc.RootElement, installed: false, isSelfContained: true)?.Name == "CryoTray-Update-0.0.104-win-x64.zip");

                // Delta micro-patch selection when currentVersion matches -from-<ver>
                const string deltaJson = """
                {
                  "assets": [
                    { "name": "CryoTray-Patch-0.0.112-from-0.0.111.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.112/CryoTray-Patch-0.0.112-from-0.0.111.zip" },
                    { "name": "CryoTray-Lite-Patch-0.0.112-from-0.0.111.zip", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.112/CryoTray-Lite-Patch-0.0.112-from-0.0.111.zip" },
                    { "name": "CryoTray-Setup-0.0.112.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.112/CryoTray-Setup-0.0.112.exe" }
                  ]
                }
                """;
                using var deltaDoc = JsonDocument.Parse(deltaJson);
                Assert(UpdateService.SelectDeltaPatchAsset(deltaDoc.RootElement, "0.0.111", isSelfContainedOverride: true)?.Name == "CryoTray-Patch-0.0.112-from-0.0.111.zip");
                Assert(UpdateService.SelectDeltaPatchAsset(deltaDoc.RootElement, "0.0.111", isSelfContainedOverride: false)?.Name == "CryoTray-Lite-Patch-0.0.112-from-0.0.111.zip");
                Assert(UpdateService.SelectDeltaPatchAsset(deltaDoc.RootElement, "0.0.109", isSelfContainedOverride: true) == null);

                // Idle auto-update safety guardrails
                var readyIdle = new AutoUpdateIdleConditions(true, true, true, false, false, false, false, false, false, false, false);
                Assert(UpdateService.CanRunIdleAutoUpdate(readyIdle));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { AutoInstallUpdates = false }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsStressRunning = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsAutopilotActive = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsFullscreenAppActive = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsDownloadTimerArmed = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsBootQueueRunning = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsStorageCleanupBusy = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsInteractiveUiOpen = true }));
                Assert(!UpdateService.CanRunIdleAutoUpdate(readyIdle with { IsCriticalLowBattery = true }));

                const string uninstallOnlyJson = """
                {
                  "assets": [
                    { "name": "CryoTray-Uninstall-0.0.104.exe", "browser_download_url": "https://github.com/ZerroDevs/CryoTray/releases/download/v0.0.104/CryoTray-Uninstall-0.0.104.exe" }
                  ]
                }
                """;
                using var uninstallDoc = JsonDocument.Parse(uninstallOnlyJson);
                Assert(UpdateService.SelectAsset(uninstallDoc.RootElement, installed: true) == null);
                Assert(UpdateService.SelectAsset(uninstallDoc.RootElement, installed: false) == null);

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
        }

        private static bool TestManifestAndRelativePathValidation()
        {
            Console.Write("[TEST] Update manifest & relative path validation... ");
            string tempDir = Path.Combine(Path.GetTempPath(), "cryotray-manifest-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                Assert(UpdateService.IsSafeRelativePath("CryoTray.exe"));
                Assert(UpdateService.IsSafeRelativePath("sub/folder/file.dll"));
                Assert(!UpdateService.IsSafeRelativePath("../CryoTray.exe"));
                Assert(!UpdateService.IsSafeRelativePath("sub/../../evil.dll"));
                Assert(!UpdateService.IsSafeRelativePath(@"C:\Windows\System32\cmd.exe"));
                Assert(!UpdateService.IsSafeRelativePath("CryoTray.exe:stream"));
                Assert(!UpdateService.IsSafeRelativePath("CON"));
                Assert(!UpdateService.IsSafeRelativePath("sub/NUL.txt"));
                Assert(!UpdateService.IsSafeRelativePath("sub/COM1"));
                Assert(!UpdateService.IsSafeRelativePath("trailing."));
                Assert(!UpdateService.IsSafeRelativePath("trailing "));

                Directory.CreateDirectory(tempDir);
                string exePath = Path.Combine(tempDir, "CryoTray.exe");
                File.WriteAllText(exePath, "binary-payload");
                string exeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exePath))).ToLowerInvariant();
                string manifestPath = Path.Combine(tempDir, "update-manifest.json");

                string validManifest = JsonSerializer.Serialize(new
                {
                    version = "0.0.104",
                    files = new[] { "CryoTray.exe" },
                    hashes = new Dictionary<string, string> { ["CryoTray.exe"] = exeHash },
                    delete = new[] { "old-file.dll" }
                });
                File.WriteAllText(manifestPath, validManifest);
                UpdateService.ValidateUpdateManifest(manifestPath, tempDir, "0.0.104");

                bool rejectedWrongVersion = false;
                try { UpdateService.ValidateUpdateManifest(manifestPath, tempDir, "0.0.105"); }
                catch (InvalidOperationException) { rejectedWrongVersion = true; }
                Assert(rejectedWrongVersion);

                File.AppendAllText(exePath, "tampered");
                bool rejectedTamperedHash = false;
                try { UpdateService.ValidateUpdateManifest(manifestPath, tempDir, "0.0.104"); }
                catch (InvalidOperationException) { rejectedTamperedHash = true; }
                Assert(rejectedTamperedHash);

                // Delta manifest validation with CryoTray.dll only + baseVersion check
                string dllPath = Path.Combine(tempDir, "CryoTray.dll");
                File.WriteAllText(dllPath, "delta-dll");
                string dllHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();
                string deltaManifestPath = Path.Combine(tempDir, "delta-manifest.json");
                File.WriteAllText(deltaManifestPath, JsonSerializer.Serialize(new
                {
                    kind = "delta",
                    baseVersion = "0.0.111",
                    version = "0.0.112",
                    files = new[] { "CryoTray.dll" },
                    hashes = new Dictionary<string, string> { ["CryoTray.dll"] = dllHash },
                    delete = Array.Empty<string>()
                }));
                UpdateService.ValidateUpdateManifest(deltaManifestPath, tempDir, "0.0.112", "0.0.111");

                bool rejectedBaseMismatch = false;
                try { UpdateService.ValidateUpdateManifest(deltaManifestPath, tempDir, "0.0.112", "0.0.110"); }
                catch (InvalidOperationException) { rejectedBaseMismatch = true; }
                Assert(rejectedBaseMismatch);

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static bool TestStatusService()
        {
            Console.Write("[TEST] Update check status... ");
            try
            {
                bool raised = false;
                Action handler = () => raised = true;
                UpdateStatusService.Instance.Changed += handler;
                try
                {
                    UpdateStatusService.Instance.Record(
                        UpdateCheckOutcome.Available, "9.9.9", "test detail");
                }
                finally
                {
                    UpdateStatusService.Instance.Changed -= handler;
                }

                var status = UpdateStatusService.Instance;
                Assert(raised);
                Assert(status.LastCheckedUtc.HasValue);
                Assert(Math.Abs((DateTime.UtcNow - status.LastCheckedUtc!.Value).TotalSeconds) < 5);
                Assert(status.Outcome == UpdateCheckOutcome.Available);
                Assert(status.Version == "9.9.9");
                Assert(status.Detail == "test detail");
                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
        }

        private static bool TestCompletionState()
        {
            Console.Write("[TEST] Update completion state... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-completion-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                UpdateStorage.RootPathOverride = testRoot;
                string current = UpdateService.CurrentVersion;
                string from = current == "0.0.0" ? "0.0.1" : "0.0.0";
                UpdateCompletionService.Clear();
                string? updateId = UpdateCompletionService.RecordPending(from, current);
                Assert(!string.IsNullOrWhiteSpace(updateId));

                // A marker is pending until the elevated updater confirms it applied.
                Assert(UpdateCompletionService.ReadPending(current) == null);
                Assert(UpdateCompletionService.MarkApplied(updateId!));

                var info = UpdateCompletionService.ReadPending(current);
                Assert(info != null);
                Assert(info!.FromVersion == from);
                Assert(info.ToVersion == current);

                UpdateCompletionService.Clear();
                Assert(UpdateCompletionService.ReadPending(current) == null);
                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, true); } catch { }
            }
        }

        private static bool TestRollbackHashVerification()
        {
            Console.Write("[TEST] Rollback hash manifest... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-rollback-hash-" + Guid.NewGuid().ToString("N"));
            string testDirectory = Path.Combine(
                testRoot, "Rollback", "verify-" + Guid.NewGuid().ToString("N"));

            try
            {
                UpdateStorage.RootPathOverride = testRoot;
                UpdateStorage.EnsureRollbackRoot();
                Directory.CreateDirectory(testDirectory);
                string file = Path.Combine(testDirectory, "CryoTray.exe");
                File.WriteAllText(file, "verified payload");

                string hash = Convert.ToHexString(
                    SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                var info = new UpdateBackupInfo
                {
                    Version = "test",
                    Path = testDirectory,
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CryoTray.exe"] = hash
                    }
                };

                Assert(UpdateBackupService.VerifyBackup(info));

                File.AppendAllText(file, "tampered");
                Assert(!UpdateBackupService.VerifyBackup(info));
                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try
                {
                    if (Directory.Exists(testRoot))
                    {
                        Directory.Delete(testRoot, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static bool TestRollbackDeletion()
        {
            Console.Write("[TEST] Rollback deletion... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-rollback-delete-" + Guid.NewGuid().ToString("N"));
            string backupDirectory = Path.Combine(testRoot, "Rollback", "previous");

            try
            {
                UpdateStorage.RootPathOverride = testRoot;
                UpdateStorage.EnsureRollbackRoot();
                Directory.CreateDirectory(backupDirectory);

                string file = Path.Combine(backupDirectory, "CryoTray.exe");
                File.WriteAllText(file, "rollback payload");
                string hash = Convert.ToHexString(
                    SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                var info = new UpdateBackupInfo
                {
                    Version = "0.0.100",
                    Path = backupDirectory,
                    CreatedUtc = DateTime.UtcNow,
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CryoTray.exe"] = hash
                    }
                };

                string manifest = Path.Combine(UpdateStorage.RollbackRoot, "backup.json");
                File.WriteAllText(manifest, JsonSerializer.Serialize(info));

                var current = UpdateBackupService.GetCurrent();
                Assert(current != null);
                Assert(current!.CreatedUtc != default);
                Assert(UpdateBackupService.GetSizeBytes(current) > 0);
                Assert(UpdateBackupService.DeleteCurrent());
                Assert(!Directory.Exists(backupDirectory));
                Assert(!File.Exists(manifest));
                Assert(UpdateBackupService.GetCurrent() == null);

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try
                {
                    if (Directory.Exists(testRoot))
                    {
                        Directory.Delete(testRoot, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static bool TestDownloadCacheClear()
        {
            Console.Write("[TEST] Download cache clear... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-download-cache-" + Guid.NewGuid().ToString("N"));
            string cacheDirectory = Path.Combine(
                testRoot, "Update", "Downloads", "cache-test");

            try
            {
                UpdateStorage.RootPathOverride = testRoot;
                UpdateStorage.EnsureUpdateRoot();
                Directory.CreateDirectory(cacheDirectory);
                File.WriteAllText(Path.Combine(cacheDirectory, "update.exe"), "update payload");
                File.WriteAllText(Path.Combine(cacheDirectory, "download.lock"), "");

                Assert(UpdateService.GetDownloadCacheSizeBytes() > 0);
                UpdateService.ClearDownloadCache();
                Assert(UpdateService.GetDownloadCacheSizeBytes() == 0);
                Assert(!Directory.Exists(cacheDirectory));

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try
                {
                    if (Directory.Exists(testRoot))
                    {
                        Directory.Delete(testRoot, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static bool TestDeveloperModeMarker()
        {
            Console.Write("[TEST] Developer mode marker... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-dev-mode-" + Guid.NewGuid().ToString("N"));
            string marker = Path.Combine(testRoot, "dev-mode");

            try
            {
                UpdateStorage.RootPathOverride = testRoot;
                UpdateStorage.EnsureUpdateRoot();
                Assert(!UpdateStorage.IsDeveloperModeEnabled);

                File.WriteAllText(marker, string.Empty);
                Assert(UpdateStorage.IsDeveloperModeEnabled);

                File.Delete(marker);
                Assert(!UpdateStorage.IsDeveloperModeEnabled);

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try
                {
                    if (Directory.Exists(testRoot))
                    {
                        Directory.Delete(testRoot, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static bool TestProtectedStorageAcl()
        {
            Console.Write("[TEST] Protected ProgramData ACL... ");
            try
            {
                UpdateStorage.EnsureUpdateRoot();
                UpdateStorage.EnsureRollbackRoot();

                var administrators = new SecurityIdentifier(
                    WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(
                    WellKnownSidType.LocalSystemSid, null);
                var users = new SecurityIdentifier(
                    WellKnownSidType.BuiltinUsersSid, null);

                foreach (string path in new[]
                {
                    UpdateStorage.RootPath,
                    UpdateStorage.UpdateRoot,
                    UpdateStorage.DownloadsRoot,
                    UpdateStorage.RollbackRoot
                })
                {
                    var security = new DirectoryInfo(path).GetAccessControl();
                    Assert(security.AreAccessRulesProtected);
                    var owner = security.GetOwner(typeof(SecurityIdentifier));
                    Assert(owner != null &&
                           (owner.Equals(administrators) || owner.Equals(system)));

                    var rules = security.GetAccessRules(
                            includeExplicit: true,
                            includeInherited: true,
                            targetType: typeof(SecurityIdentifier))
                        .Cast<FileSystemAccessRule>()
                        .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                        .ToList();

                    Assert(rules.Any(rule =>
                        rule.IdentityReference.Equals(administrators) &&
                        rule.FileSystemRights.HasFlag(FileSystemRights.FullControl)));
                    Assert(rules.Any(rule =>
                        rule.IdentityReference.Equals(system) &&
                        rule.FileSystemRights.HasFlag(FileSystemRights.FullControl)));
                    Assert(!rules.Any(rule => rule.IdentityReference.Equals(users)));
                }

                string target = Path.Combine(
                    UpdateStorage.DownloadsRoot, "reparse-target-" + Guid.NewGuid().ToString("N"));
                string link = Path.Combine(
                    UpdateStorage.DownloadsRoot, "reparse-link-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(target);
                try
                {
                    using var mklink = Process.Start(new ProcessStartInfo(
                        "cmd.exe",
                        $"/c mklink /J \"{link}\" \"{target}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    Assert(mklink != null);
                    mklink!.WaitForExit();
                    Assert(mklink.ExitCode == 0);

                    bool rejected = false;
                    try
                    {
                        UpdateStorage.SecureDirectory(link);
                    }
                    catch (InvalidOperationException)
                    {
                        rejected = true;
                    }

                    Assert(rejected);
                }
                finally
                {
                    try { if (Directory.Exists(link)) { Directory.Delete(link, false); } } catch { }
                    try { if (Directory.Exists(target)) { Directory.Delete(target, true); } } catch { }
                }

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
        }

        private static bool TestUntrustedRollbackRootIsRejected()
        {
            Console.Write("[TEST] Untrusted rollback root... ");
            string? previousRoot = UpdateStorage.RootPathOverride;
            string testRoot = Path.Combine(
                Path.GetTempPath(), "cryotray-rollback-root-" + Guid.NewGuid().ToString("N"));
            string rollbackRoot = Path.Combine(testRoot, "Rollback");
            string fakeBackup = Path.Combine(rollbackRoot, "fake-backup");

            try
            {
                Directory.CreateDirectory(fakeBackup);
                string fakeExecutable = Path.Combine(fakeBackup, "CryoTray.exe");
                File.WriteAllText(fakeExecutable, "attacker-controlled payload");
                string hash = Convert.ToHexString(
                    SHA256.HashData(File.ReadAllBytes(fakeExecutable))).ToLowerInvariant();
                var maliciousManifest = new UpdateBackupInfo
                {
                    Version = "9.9.9",
                    Path = fakeBackup,
                    Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["CryoTray.exe"] = hash
                    }
                };
                File.WriteAllText(
                    Path.Combine(rollbackRoot, "backup.json"),
                    JsonSerializer.Serialize(maliciousManifest));

                // The temporary root has inherited, unprotected ACLs, which is the
                // condition a standard user can create under ProgramData.
                UpdateStorage.RootPathOverride = testRoot;
                Assert(UpdateBackupService.GetCurrent() == null);
                Assert(!Directory.Exists(fakeBackup));
                Assert(!File.Exists(Path.Combine(rollbackRoot, "backup.json")));

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                UpdateStorage.RootPathOverride = previousRoot;
                try
                {
                    if (Directory.Exists(testRoot))
                    {
                        Directory.Delete(testRoot, true);
                    }
                }
                catch
                {
                }
            }
        }

        private static bool TestApplicationDirectoryProtection()
        {
            Console.Write("[TEST] Protected application folder... ");
            // A real installed app lives under Program Files. Using ProgramData
            // made this test depend on the hosted runner's parent ACLs.
            string programFiles = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles);
            string testDirectory = Path.Combine(
                programFiles, "CryoTray-Protect-Test-" + Guid.NewGuid().ToString("N"));
            string unsafeDirectory = Path.Combine(
                Path.GetTempPath(), "cryotray-location-" + Guid.NewGuid().ToString("N"));

            try
            {
                if (string.IsNullOrWhiteSpace(programFiles))
                {
                    throw new InvalidOperationException("Program Files path is unavailable.");
                }

                UpdateStorage.EnsureUpdateRoot();
                Directory.CreateDirectory(testDirectory);
                File.WriteAllText(Path.Combine(testDirectory, "CryoTray.exe"), "test");

                UpdateStorage.EnsureApplicationDirectoryProtected(testDirectory);

                var administrators = new SecurityIdentifier(
                    WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(
                    WellKnownSidType.LocalSystemSid, null);
                var users = new SecurityIdentifier(
                    WellKnownSidType.BuiltinUsersSid, null);

                var security = new DirectoryInfo(testDirectory).GetAccessControl();
                Assert(security.AreAccessRulesProtected, "ACL inheritance is not protected.");
                var owner = security.GetOwner(typeof(SecurityIdentifier));
                Assert(owner != null &&
                       (owner.Equals(administrators) || owner.Equals(system)),
                    $"Unexpected owner: {owner?.Value ?? "null"}.");

                var rules = security.GetAccessRules(
                        includeExplicit: true,
                        includeInherited: true,
                        targetType: typeof(SecurityIdentifier))
                    .Cast<FileSystemAccessRule>()
                    .Where(rule => rule.AccessControlType == AccessControlType.Allow)
                    .ToList();

                Assert(rules.Any(rule =>
                    rule.IdentityReference.Equals(users) &&
                    rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute)),
                    "Users read and execute rule is missing.");
                Assert(!rules.Any(rule =>
                    rule.IdentityReference.Equals(users) &&
                    (rule.FileSystemRights & (FileSystemRights.Write |
                        FileSystemRights.Delete |
                        FileSystemRights.ChangePermissions |
                        FileSystemRights.TakeOwnership)) != 0),
                    "Users still has write or ownership rights.");
                Assert(UpdateStorage.IsSafeApplicationLocation(testDirectory),
                    "Protected Program Files folder was rejected.");

                Directory.CreateDirectory(unsafeDirectory);
                var unsafeSecurity = new DirectorySecurity();
                unsafeSecurity.AddAccessRule(new FileSystemAccessRule(
                    users,
                    FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                new DirectoryInfo(unsafeDirectory).SetAccessControl(unsafeSecurity);
                Assert(!UpdateStorage.IsSafeApplicationLocation(unsafeDirectory),
                    "User-writable temp folder was accepted.");

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                try { if (Directory.Exists(testDirectory)) { Directory.Delete(testDirectory, true); } } catch { }
                try { if (Directory.Exists(unsafeDirectory)) { Directory.Delete(unsafeDirectory, true); } } catch { }
            }
        }

        private static bool TestInstallationClassification()
        {
            Console.Write("[TEST] Installed and portable classification... ");
            string programFiles = Environment.GetFolderPath(
                Environment.SpecialFolder.ProgramFiles);
            string testDirectory = Path.Combine(
                programFiles, "CryoTray-Install-Test-" + Guid.NewGuid().ToString("N"));
            string portableDirectory = Path.Combine(
                UpdateStorage.RootPath, "portable-test-" + Guid.NewGuid().ToString("N"));

            try
            {
                if (string.IsNullOrWhiteSpace(programFiles))
                {
                    throw new InvalidOperationException("Program Files path is unavailable.");
                }

                UpdateStorage.EnsureUpdateRoot();
                Directory.CreateDirectory(testDirectory);
                Directory.CreateDirectory(portableDirectory);

                // A portable copy under Program Files has no Inno uninstaller.
                Assert(!UpdateInstallationService.IsInstalledAt(testDirectory));

                File.WriteAllText(Path.Combine(testDirectory, "unins000.exe"), string.Empty);
                Assert(UpdateInstallationService.IsInstalledAt(testDirectory));

                File.Delete(Path.Combine(testDirectory, "unins000.exe"));
                File.WriteAllText(Path.Combine(testDirectory, "unins001.exe"), string.Empty);
                Assert(UpdateInstallationService.IsInstalledAt(testDirectory));

                // The same marker outside Program Files does not make a portable copy installed.
                File.WriteAllText(Path.Combine(portableDirectory, "unins000.exe"), string.Empty);
                Assert(!UpdateInstallationService.IsInstalledAt(portableDirectory));

                Console.WriteLine("PASSED");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAILED: {ex.Message}");
                return false;
            }
            finally
            {
                try { if (Directory.Exists(testDirectory)) { Directory.Delete(testDirectory, true); } } catch { }
                try { if (Directory.Exists(portableDirectory)) { Directory.Delete(portableDirectory, true); } } catch { }
            }
        }

        private static void Assert(bool condition)
        {
            if (!condition)
            {
                throw new InvalidOperationException("Assertion failed.");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
