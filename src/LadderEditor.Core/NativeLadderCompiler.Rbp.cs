using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    // The implementation version is independent of the RBP wire format.
    internal sealed record RbpProfile(string FirmwareIdentity, int MaxRequest, int MaxReply,
        int MaxRead, int Groups, int ItemsPerGroup, int PollMs, int TxSpacingUs);

    // Eight 16-bit engineering slots and the exact build hash take at most
    // 52 + 3 * 8 bytes. Keep the Lite reply, pacing and zero watch groups.
    private static readonly RbpProfile Lite = new("rbp-serial-lite-v3/", 76, 128, 8, 0, 0, 200, TxSpacingUs: 180);
    private static readonly RbpProfile Mega = new("rbp-serial-v4/", 128, 256, 16, 4, 16, 200, TxSpacingUs: 0);
    private static readonly RbpProfile Esp32Usb = Mega with { FirmwareIdentity = "rbp-esp32-usb-v2/" };
    private static readonly RbpProfile Esp32Bench = new("rbp-wifi-tls12-bench-v1/", 128, 256, 16, 4, 16, 125, TxSpacingUs: 0);
    internal static readonly RbpProfile StandardTcp = Esp32Bench with { FirmwareIdentity = "rbp-standard-tcp-v2/" };
    internal static readonly RbpProfile UsbAndTcp = StandardTcp with { FirmwareIdentity = "rbp-esp32-usb-and-tcp-v1/" };
    internal static readonly RbpProfile SecureTcp = StandardTcp with { FirmwareIdentity = "rbp-esp32-secure-v1/" };
    internal static readonly RbpProfile SecureAndStandard = StandardTcp with { FirmwareIdentity = "rbp-esp32-secure-and-standard-v1/" };
    public static bool SupportsRbpStandardTcp(ControllerTarget? target) => SupportsWifi(target);

    internal static RbpProfile? SerialProfile(ControllerTarget? target) => BoardProfiles.Find(target) switch
    {
        { Avr: not null, Chip: "ATmega328P" } => Lite,
        { Avr: not null, Chip: "ATmega2560" } => Mega,
        { Esp32: not null } => Esp32Usb,
        _ => null
    };

    public static bool SupportsRbpSerial(ControllerTarget? target) => SerialProfile(target) != null;
    public static bool SupportsRbpEditorUsb(ControllerTarget? board) => SupportsRbpSerial(board);
    public static bool SupportsRbpProjectArchive(ControllerTarget? board) => SupportsRbpEditorUsb(board);

    private sealed partial class Builder
    {
        private IReadOnlyList<PublishedTag> _rbpPublishedTags = [];
        private IReadOnlyList<NativeWatchTag> _rbpEngineeringWatches = [];

        private IReadOnlyList<NativeWatchTag> WriteRbpMonitor(StringBuilder code, string buildId, out Guid? catalog)
        {
            var profile = Profile;
            var tags = _rbpPublishedTags = RbpDirectory.Build(project, _ => true);
            catalog = RbpDirectory.DirectoryId(project.Id, tags);
            var directory = EncodeDirectory(project.Id, catalog.Value, tags, profile.MaxReply);
            if (board.Avr is { } avr && directory.Length >= avr.FlashBytes)
                throw new InvalidDataException($"The RBP tag directory exceeds the {BoardName}'s program flash.");

            // The published tables contain only global leaves. The editor has its
            // own build-specific slot map, never part of the RBP directory.
            var watches = new NativeWatchTag[tags.Count];
            if (UsbEngineering) code.AppendLine("// RBP USB editor. Physical access permits live control.");
            if (HasNetworkSetup || link == RbpLink.Tls12Bench)
            {
                if (Secure) code.AppendLine("// Paired editor over mutual TLS 1.2. Provisioned via USB.");
                if (HasStandardTcp) code.AppendLine("// RBP Standard TCP. Read-only global tags, no encryption or authentication.");
                if (link == RbpLink.Tls12Bench) code.AppendLine("// Read-only RBP Wi-Fi bench. Explicit TLS 1.2 only, provisioned by USB.");
                code.AppendLine("#define RBP_NETWORK_CLIENTS 2");
                code.AppendLine("static uint8_t rbpDeviceId[16];");
            }
            code.AppendLine($"static constexpr uint16_t rbpMaxRequest = {profile.MaxRequest}, rbpMaxReply = {profile.MaxReply}, rbpMaxRead = {profile.MaxRead};");
            code.AppendLine($"static constexpr uint16_t rbpPollMs = {profile.PollMs};");
            if (Secure || link == RbpLink.UsbAndTcp)
                code.AppendLine($"static constexpr uint16_t rbpUsbPollMs = {Esp32Usb.PollMs};");
            code.AppendLine($"static constexpr uint16_t rbpTxSpacingUs = {profile.TxSpacingUs};");
            code.AppendLine($"#define RBP_WATCH_GROUPS {profile.Groups}");
            code.AppendLine($"static constexpr uint8_t rbpGroups = RBP_WATCH_GROUPS, rbpPerGroup = {profile.ItemsPerGroup};");
            code.AppendLine($"static const uint16_t rbpSlots = {tags.Count};");
            code.AppendLine("static const void* const rbpValues[] PROGMEM = {");
            if (tags.Count == 0) code.AppendLine("  nullptr,");
            foreach (var tag in tags)
            {
                var slot = _slots[tag.Slot];
                var binding = tag.Reference.Binding;
                if (slot.Watch.RoutineId != Guid.Empty || slot.Watch.Binding.TagId != binding.TagId ||
                    !slot.Watch.Binding.Steps.SequenceEqual(binding.Steps))
                    throw new InvalidDataException($"RBP slot {tag.Slot} does not match the native storage for {tag.Path}.");
                watches[tag.Slot] = slot.Watch with { Name = tag.Path };
                code.AppendLine($"  &{slot.Variable}, // {tag.Path}");
            }
            code.AppendLine("};");
            WriteFlashBytes(code, "rbpDirectory", directory);
            if (UsbEngineering || HasNetworkSetup)
            {
                code.AppendLine("#define RBP_BUILD_ID 1");
                WriteFlashBytes(code, "rbpBuildId", Convert.FromHexString(buildId));
            }
            if (UsbEngineering) WriteRbpEngineering(code, tags.Count);
            if (UsesUdint) code.AppendLine("#define RBP_UDINT 1");
            using var source = new StreamReader(typeof(NativeLadderCompiler).Assembly.GetManifestResourceStream("RbpSerial.h")!);
            code.AppendLine(source.ReadToEnd());
            if (Secure)
            {
                using var pairing = new StreamReader(typeof(NativeLadderCompiler).Assembly.GetManifestResourceStream("RbpSecureProvisioning.h")!);
                code.AppendLine(pairing.ReadToEnd());
            }
            if (HasNetworkSetup) code.AppendLine(Esp32NetworkSetup.RbpProvisioning);
            if (HasNetworkSetup || link == RbpLink.Tls12Bench)
            {
                using var network = new StreamReader(typeof(NativeLadderCompiler).Assembly.GetManifestResourceStream("RbpEsp32Bench.h")!);
                code.AppendLine(network.ReadToEnd());
            }
            return Array.AsReadOnly(watches);
        }

        private void WriteRbpEngineering(StringBuilder code, int globals)
        {
            // Globals are the prefix of the native scalar slots. The bit aliases
            // between private and dynamic IDs are deliberately left unmapped.
            var privateSlots = _slots.Skip(globals).ToArray();
            _rbpEngineeringWatches = Array.AsReadOnly(privateSlots.Select(slot => slot.Watch)
                .Concat(DynamicWatches).Concat(SystemSlots.Select(slot => slot.Watch)).ToArray());
            code.AppendLine("#define RBP_ENGINEERING 1");
            if (HasButtons) code.AppendLine("#define RBP_BUTTON_LEASE 1");
            code.AppendLine($"static constexpr uint16_t rbpLastNativeSlot = {SystemSlots[^1].Watch.Id};");
            code.AppendLine($"static constexpr uint8_t rbpAccepted = {NativeControl.WriteAccepted}, rbpFaulted = {NativeControl.WriteFaulted}, rbpInvalid = {NativeControl.WriteInvalid};");
            code.AppendLine("static bool rbpEngineeringSource(uint16_t slot, uint8_t& type, const void*& source) {");
            if (privateSlots.Length != 0)
            {
                Emit(code, 1, "const uint16_t offset = slot - rbpSlots;");
                Emit(code, 1, $"if (offset < {privateSlots.Length}) {{");
                Emit(code, 2, "static const void* const values[] PROGMEM = {");
                foreach (var slot in privateSlots) Emit(code, 3, $"&{slot.Variable},");
                Emit(code, 2, "};");
                Emit(code, 2, "static const uint8_t types[] PROGMEM = {");
                WriteBytes(code, privateSlots.Select(slot => WireType(slot.Watch)).ToArray());
                Emit(code, 2, "type = pgm_read_byte(&types[offset]);");
                Emit(code, 2, "source = pgm_read_ptr(&values[offset]);");
                Emit(code, 2, "return true;");
                Emit(code, 1, "}");
            }
            Emit(code, 1, "switch (slot) {");
            foreach (var (watch, location) in _dynamicWatches)
            {
                Emit(code, 2, $"case {watch.Id}: {{");
                Emit(code, 3, $"const uint32_t index = static_cast<uint32_t>({location.Index.Variable});");
                Emit(code, 3, $"type = {WireType(watch)};");
                Emit(code, 3, $"source = index < {location.Count} ? pgm_read_ptr(&{location.Projection.Table}[index]) : nullptr;");
                Emit(code, 3, "return true;");
                Emit(code, 2, "}");
            }
            foreach (var slot in SystemSlots)
                Emit(code, 2, $"case {slot.Watch.Id}: type = {WireType(slot.Watch)}; source = &{slot.Variable}; return true;");
            Emit(code, 2, "default: return false;");
            Emit(code, 1, "}");
            code.AppendLine("}");

            static byte WireType(NativeWatchTag watch) => watch.Type.Kind switch
            {
                ValueKind.Boolean => 0,
                ValueKind.SignedInteger => 1,
                ValueKind.Real => 2,
                ValueKind.UnsignedInteger => 8,
                _ => throw new InvalidDataException("Unsupported engineering slot type.")
            };
        }

        // The runtime can page by slot and binary-search by key or case-folded path without
        // copying the directory into RAM. AVR offsets are little-endian and span flash banks.
        private static byte[] EncodeDirectory(Guid projectId, Guid catalog, IReadOnlyList<PublishedTag> tags, int maxReply)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write(projectId.ToByteArray(bigEndian: true));
            writer.Write(catalog.ToByteArray(bigEndian: true));
            var keys = tags.OrderBy(tag => tag.Key).ToArray();
            var paths = tags.OrderBy(tag => tag.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            var offset = 32 + 8 * tags.Count;
            // The widest BROWSE envelope takes 19 bytes, and the entry overhead up to 25.
            int pathLimit = maxReply - 19 - 25;
            foreach (var tag in tags)
            {
                if (tag.Path.Length > pathLimit)
                    throw new InvalidDataException($"Shorten {tag.Path} to at most {pathLimit} bytes for this board's RBP directory.");
                writer.Write(offset);
                writer.Write(keys[tag.Slot].Slot);
                writer.Write(paths[tag.Slot].Slot);
                offset += 18 + tag.Path.Length;
            }
            foreach (var tag in tags)
            {
                writer.Write((byte)tag.Type);
                writer.Write((byte)tag.Path.Length);
                writer.Write(tag.Key.ToByteArray(bigEndian: true));
                writer.Write(Encoding.ASCII.GetBytes(tag.Path));
            }
            return bytes.ToArray();
        }
    }
}
