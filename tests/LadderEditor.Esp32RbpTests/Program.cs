using LadderEditor.Core;

PairingTests.Run();

if (args is not ([] or ["--sketch" or "--standard-tcp-sketch" or "--usb-sketch" or "--combined-sketch" or "--secure-sketch" or "--dual-sketch" or "--archive-sketch", _]))
    throw new ArgumentException("Choose --sketch, --standard-tcp-sketch, --usb-sketch, --combined-sketch, --secure-sketch, --dual-sketch or --archive-sketch and a directory.");

var project = ProjectFile.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "traffic.json")));
BuildCenter.Activate(project, BuildCenter.AddTarget(project, "USB", BuildSystem.NativeCode, BuildCenter.ArduinoNano).Id);
Reject(project);

RejectSecure(project, BuildCenter.ActiveTarget(project)!);
var target = BuildCenter.AddTarget(project, "Bench", BuildSystem.NativeCode, Esp32ProgramImage.Target);
BuildCenter.Activate(project, target.Id);
var ordinary = NativeLadderCompiler.Compile(project);
var bench = NativeLadderCompiler.CompileEsp32Bench(project);
var sketch = bench.SketchSource;
if (ordinary.RbpTls12Bench || !bench.RbpTls12Bench || bench.RbpSerial || bench.MappedPins != 0 ||
    ordinary.BuildId == bench.BuildId || bench.ProgramSignature != ordinary.ProgramSignature ||
    bench.ProjectArchiveBytes != 0 || bench.ButtonSlots.Count != 0 || bench.Watches.Count != 8 ||
    bench.Watches.Any(w => w.RoutineId != Guid.Empty) ||
    NativeLadderCompiler.Compile(project).SketchSource != ordinary.SketchSource)
    throw new InvalidOperationException("Bench build changed the program, enabled I/O, or leaked into normal firmware.");

if (sketch.Contains("plcMonitorBuildId") || sketch.Contains("Preferences.h") || sketch.Contains("plcTcpFrame") ||
    !sketch.Contains("MBEDTLS_SSL_VERIFY_REQUIRED") || !sketch.Contains("RBP_NETWORK_CLIENTS 2") ||
    !sketch.Contains("WiFi.persistent(false)") || ordinary.SketchSource.Contains("RBP BENCH READY"))
    throw new InvalidOperationException("Missing bench isolation or mutual authentication.");

var originalFingerprint = BuildCenter.InputFingerprint(project, target);
if (!BuildCenter.UsesRbpSerial(target) || !ordinary.RbpSerial || BuildCenter.UsesRbpSecureTcp(target) ||
    ordinary.RbpStandardTcp || ordinary.SketchSource.Contains("#define RBP_STANDARD_TCP 1") ||
    ordinary.SketchSource != BuildCenter.PrepareNativeBuild(project, target).SketchSource)
    throw new InvalidOperationException("New projects must default to USB, without a listener.");

// Obsolete settings in existing files must not enable sharing or storage.
var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
var restored = BuildCenter.ActiveTarget(saved)!;
foreach (var old in new[] { "storeNativeProject", "rbpStandardTcp", "rbpUsbAndTcp" })
{
    var before = ProjectFile.Serialize(project);
    var marker = $"\"id\": \"{target.Id}\"";
    if (!before.Contains(marker)) throw new InvalidOperationException("Build target missing from test project.");
    var migrated = ProjectFile.Deserialize(before.Replace(marker, marker + $", \"{old}\": true"));
    var current = BuildCenter.ActiveTarget(migrated)!;
    if (!BuildCenter.UsesRbpSerial(current) || BuildCenter.UsesRbpSecureTcp(current) ||
        BuildCenter.UsesNativeProject(current) || ProjectFile.Serialize(migrated).Contains(old) ||
        BuildCenter.PrepareNativeBuild(migrated, current).BuildId != ordinary.BuildId)
        throw new InvalidOperationException("Old sharing settings enabled a listener or project storage.");
}
var tcp = NativeLadderCompiler.CompileRbpStandardTcp(project);
if (tcp.ProjectArchiveBytes != 0 || !tcp.RbpStandardTcp || tcp.RbpSerial || tcp.RbpTls12Bench ||
    tcp.MappedPins != 0 || tcp.Watches.Count != 8 || tcp.BuildId == bench.BuildId ||
    tcp.BuildId == ordinary.BuildId || tcp.ProgramSignature != ordinary.ProgramSignature ||
    !tcp.RbpCatalogId.HasValue || tcp.RbpCatalogId != bench.RbpCatalogId)
    throw new InvalidOperationException("Invalid Standard TCP catalog, program or build identity.");
var standard = tcp.SketchSource;
if (!BuildCenter.UsesRbpSerial(restored) || tcp.RbpEngineeringWatches.Count != 0 ||
    !standard.Contains("#define RBP_BUILD_ID 1") || standard.Contains("#define RBP_ENGINEERING 1") ||
    standard.Contains("plc_rbp_usb") || sketch.Contains("plc_rbp_usb"))
    throw new InvalidOperationException("Standard TCP must verify the build without exposing engineering reads.");
if (!standard.Contains("#define RBP_STANDARD_TCP 1") || !standard.Contains("plc_rbp_net") ||
    !standard.Contains(tcp.BuildId) || !standard.Contains("RBP_NETWORK_CLIENTS 2") ||
    standard.Contains("plcTcpFrame") || standard.Contains("plcMonitorProject[] PROGMEM") ||
    standard.Contains("#define RBP_PROJECT_ARCHIVE 1"))
    throw new InvalidOperationException("Standard TCP must use isolated provisioning and read-only RBP.");
saved.Network = new ControllerNetworkSettings
{
    WifiSsid = "example-network", ProtectedWifiPassword = "example-protected-value", TcpPort = 50011
};
BuildCenter.SynchronizeActiveTarget(saved);
if (NativeLadderCompiler.CompileRbpStandardTcp(saved).SketchSource != standard)
    throw new InvalidOperationException("Wi-Fi settings must be provisioned separately from the generated sketch.");
BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
var usb = BuildCenter.PrepareNativeBuild(project, target);
if (!BuildCenter.UsesRbpSerial(target) || !usb.RbpSerial || usb.RbpStandardTcp ||
    usb.RbpEngineeringWatches.Count != 4 || usb.RbpEngineeringWatches.Any(w => w.Binding.TagId != Catalog.SystemTag.Id) ||
    usb.BuildId == tcp.BuildId || usb.RbpCatalogId != tcp.RbpCatalogId || usb.RbpPublishedTags.Count != 8 ||
    !usb.SketchSource.Contains("#define RBP_ENGINEERING 1") || !usb.SketchSource.Contains("#define RBP_USB_NVS 1") ||
    !usb.SketchSource.Contains("plc_rbp_usb") || usb.SketchSource.Contains("WiFi.h") ||
    usb.ProjectArchiveBytes != 0 || usb.MappedPins != 0)
    throw new InvalidOperationException("Invalid USB-only ESP32 editor monitor.");
var usbFingerprint = BuildCenter.InputFingerprint(project, target);
var combined = NativeLadderCompiler.CompileRbpUsbAndTcp(project);
if (!combined.RbpSerial || !combined.RbpStandardTcp || combined.RbpSecureTcp ||
    combined.RbpCatalogId != usb.RbpCatalogId || combined.RbpEngineeringWatches.Count != usb.RbpEngineeringWatches.Count ||
    !combined.SketchSource.Contains("#define RBP_USB_AND_TCP 1") || combined.ProjectArchiveBytes != 0)
    throw new InvalidOperationException("Unexpected USB + Standard TCP bench firmware.");
RejectSecure(project, target, port: 65536);
BuildCenter.ConfigureRbp(target, wifi: true, reader: false);
var secure = BuildCenter.PrepareNativeBuild(project, target);
var secureFingerprint = BuildCenter.InputFingerprint(project, target);
if (!secure.RbpSerial || !secure.RbpSecureTcp || secure.RbpStandardTcp ||
    !BuildCenter.UsesRbpSerial(target) || BuildCenter.UsesRbpStandardTcp(target) ||
    !secure.SketchSource.Contains("#define RBP_SECURE_TCP 1") ||
    secure.SketchSource.Contains("#define RBP_PLAIN_READER 1") ||
    secure.ProjectArchiveBytes != 0 || secure.RbpCatalogId != tcp.RbpCatalogId ||
    secureFingerprint == usbFingerprint || secure.BuildId == combined.BuildId)
    throw new InvalidOperationException("Secure-only build enabled an unpaired reader or reused a previous identity.");
BuildCenter.ConfigureRbp(target, wifi: true, reader: true);
var dual = BuildCenter.PrepareNativeBuild(project, target);
saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
restored = BuildCenter.ActiveTarget(saved)!;
if (!BuildCenter.UsesRbpSecureTcp(restored) || !BuildCenter.UsesRbpStandardTcp(restored) ||
    restored.RbpReaderPort != 49443 || dual.BuildId == secure.BuildId || dual.BuildId == combined.BuildId ||
    !dual.RbpSecureTcp || !dual.RbpStandardTcp || !dual.RbpSerial || dual.RbpTls12Bench ||
    !dual.SketchSource.Contains("#define RBP_PLAIN_READER 1") ||
    !dual.SketchSource.Contains("MBEDTLS_SSL_VERIFY_REQUIRED") ||
    dual.RbpCatalogId != secure.RbpCatalogId || dual.ProgramSignature != secure.ProgramSignature ||
    BuildCenter.InputFingerprint(saved, restored) == secureFingerprint)
    throw new InvalidOperationException("Dual listener settings, build identity or isolation failed.");
saved.Network = new ControllerNetworkSettings { WifiSsid = "test", ProtectedWifiPassword = "keep-private", TcpPort = 50444 };
BuildCenter.SynchronizeActiveTarget(saved);
if (BuildCenter.PrepareNativeBuild(saved, restored).SketchSource != dual.SketchSource)
    throw new InvalidOperationException("Dual firmware changed with local credentials or after save.");
var archived = ArchiveTests.Run(saved);
BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
Console.WriteLine("ESP32 Secure TCP and optional read-only listener checks passed.");
if (BuildCenter.UsesNativeProject(target) || target.RbpReaderPort != 0)
    throw new InvalidOperationException("USB-only selection retained a reader or enabled storage.");
if (originalFingerprint != BuildCenter.InputFingerprint(project, target))
    throw new InvalidOperationException("Switching back changed the original build.");
Console.WriteLine($"ESP32 Standard TCP checks passed. {tcp.Watches.Count} tags, {tcp.MappedPins} pins. Build ID {tcp.BuildId}");

project.IoBindings.Add(new(project.GlobalTags[0].Id, IoDirection.Output, "GPIO 18")
    { Pin = 18, Function = IoPinFunction.DigitalOutput });
Reject(project);
var mapped = NativeLadderCompiler.CompileRbpStandardTcp(project);
if (mapped.MappedPins != 1 || mapped.BuildId == tcp.BuildId || mapped.ProjectArchiveBytes != 0)
    throw new InvalidOperationException("Standard TCP lost the native pin mapping or reused an unmapped image.");
Console.WriteLine($"ESP32 TLS 1.2 bench checks passed. {bench.Rungs} rungs, {bench.Watches.Count} tags, {bench.MappedPins} pins.");
if (args is [var mode, var path])
{
    var directory = Directory.CreateDirectory(path);
    File.WriteAllText(Path.Combine(directory.FullName, directory.Name + ".ino"),
        mode == "--sketch" ? sketch : mode == "--usb-sketch" ? usb.SketchSource :
        mode == "--combined-sketch" ? combined.SketchSource : mode == "--secure-sketch" ? secure.SketchSource :
        mode == "--dual-sketch" ? dual.SketchSource : mode == "--archive-sketch" ? archived.SketchSource : standard);
}

static void RejectSecure(LadderProject project, ProjectBuildTarget target, int port = 0)
{
    target.RbpSecureTcp = true;
    target.RbpReaderPort = port;
    try { BuildCenter.PrepareNativeBuild(project, target); }
    catch (InvalidDataException e) when (e.Message.Contains("Secure TCP")) { return; }
    finally { target.RbpSecureTcp = false; target.RbpReaderPort = 0; }
    throw new InvalidOperationException("Secure TCP accepted an incompatible target or port.");
}

static void Reject(LadderProject project)
{
    try { NativeLadderCompiler.CompileEsp32Bench(project); }
    catch (InvalidDataException e) when (e.Message.Contains("Wi-Fi bench")) { return; }
    throw new InvalidOperationException("Bench accepted a different board or assigned pins.");
}
