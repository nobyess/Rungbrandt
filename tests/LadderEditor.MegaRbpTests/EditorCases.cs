using LadderEditor.Core;
using Rbp.Client;
using static LadderEditor.MegaRbpTests.Program;

namespace LadderEditor.MegaRbpTests;

internal static class EditorCases
{
    internal static async Task CheckDownloadPortAsync()
    {
        int checks = 0;
        await RbpEditorMonitor.WaitForDownloadPortAsync("COM6",
            () => ++checks == 1 ? ["COM60", "COM7"] : ["COM7", "com6"], default);
        Check(checks == 2, "The editor chose another USB port during re-enumeration.");
        using var cancel = new CancellationTokenSource();
        try
        {
            await RbpEditorMonitor.WaitForDownloadPortAsync("COM6", () =>
            {
                cancel.Cancel();
                return ["COM7"];
            }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Cancellation did not stop the USB post-download wait.");
    }

    internal static async Task CheckLegacyLiteAsync()
    {
        // Firmware from before Lite USB controls has no build identity. Leave
        // users a route to monitor it without enabling editor commands.
        using var client = new Connection();
        var peer = new Peer(null, null, null, 8, 200, 0x11f);
        try
        {
            await RbpEditorMonitor.VerifyAsync(client, peer, "", Guid.Empty, null, true, null, default);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("RBP Explorer")) { return; }
        throw new InvalidOperationException("The editor accepted old read-only Lite firmware.");
    }

    internal static async Task CheckControlsAsync(string firmware, LadderProject project, NativeLadderBuild rbp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        var serial = new SerialHarness(firmware);
        using var monitor = await RbpEditorMonitor.OpenAsync(rbp, project.Id,
            (client, ct) => client.OpenAsync(serial, ct), token, usb: true);
        Check(monitor.CanWrite && monitor.CanSetMode && monitor.CanPress, "Missing USB controls.");
        ushort Public(string path) => rbp.Watches.Single(w => w.Name == path).Id;
        var manual = Public("Global.Manual");
        var button = rbp.ButtonSlots.Values.Single();
        var count = rbp.RbpEngineeringWatches.Single(w => w.Name.EndsWith(".PrivateCount", StringComparison.Ordinal)).Id;
        var pre = Public("Global.Cycle.PRE");
        var gain = Public("Global.Gain");
        var acc = Public("Global.Cycle.ACC");
        ushort[] visible = [manual, button, gain, pre, acc, count];
        Check(await monitor.SetModeAsync(SimulatorMode.Stop, token) == null && monitor.Mode == SimulatorMode.Stop,
            "Stop was not acknowledged.");
        var flags = Public("Global.Flags");
        var privateFlags = rbp.RbpEngineeringWatches.Single(w => w.Name == "Main.PrivateFlags").Id;
        var onTime = rbp.RbpEngineeringWatches.Single(w => Catalog.IsOnTime(w.Binding)).Id;
        ushort[] words = [flags, privateFlags, onTime];
        await monitor.PollAsync(words, false, token);
        await monitor.PollAsync(words, false, token);
        var firstUptime = monitor.Value(onTime);
        Check(monitor.Value(flags) == LiveScalar.FromUnsigned(uint.MaxValue) &&
            monitor.Value(privateFlags) == LiveScalar.FromUnsigned(0) &&
            firstUptime is { Kind: ValueKind.UnsignedInteger }, "Unexpected initial UDINT samples.");
        Check(await monitor.WriteAsync(flags, LiveScalar.FromSigned(1), false, null, token) != null &&
            await monitor.WriteAsync(flags, LiveScalar.FromUnsigned(1UL << 32), false, null, token) != null &&
            await monitor.WriteAsync(onTime, null, true, 31, token) != null &&
            await monitor.WriteAsync(privateFlags, null, true, 32, token) != null, "Invalid UDINT write accepted.");
        Check(await monitor.WriteAsync(flags, null, true, 31, token) == null &&
            await monitor.WriteAsync(privateFlags, LiveScalar.FromUnsigned(uint.MaxValue), false, null, token) == null &&
            await monitor.WriteAsync(privateFlags, LiveScalar.FromBoolean(false), false, 0, token) == null,
            "UDINT bit or word write failed.");
        await monitor.PollAsync(words, false, token);
        await monitor.PollAsync(words, false, token);
        Check(monitor.Value(flags) == LiveScalar.FromUnsigned(0x7fffffff) &&
            monitor.Value(privateFlags) == LiveScalar.FromUnsigned(uint.MaxValue - 1) &&
            monitor.Value(onTime)?.Unsigned > firstUptime?.Unsigned, "UDINT readback or OnTime in Stop failed.");
        Check(await monitor.SetButtonAsync(button, true, 123, default, token) != null,
            "Pressed a button in Stop.");
        Check(await monitor.WriteAsync(button, LiveScalar.FromBoolean(true), false, null, token) != null &&
            await monitor.WriteAsync(Public("Input.Sensor"), null, true, null, token) != null &&
            await monitor.WriteAsync(pre, LiveScalar.FromSigned(-1), false, null, token) != null &&
            await monitor.WriteAsync(count, LiveScalar.FromSingle(1), false, null, token) != null,
            "Protected or invalid write accepted.");
        var poll = monitor.PollAsync(visible, false, token);
        var toggle = monitor.WriteAsync(manual, null, true, null, token);
        await Task.WhenAll(poll, toggle);
        Check(await toggle == null && monitor.Value(manual) != LiveScalar.FromBoolean(false), "A stale value survived a toggle.");
        Check(await monitor.WriteAsync(gain, LiveScalar.FromSingle(2.5f), false, null, token) == null &&
            await monitor.WriteAsync(pre, LiveScalar.FromSigned(13000), false, null, token) == null &&
            await monitor.WriteAsync(acc, LiveScalar.FromSigned(250), false, null, token) == null &&
            await monitor.WriteAsync(count, LiveScalar.FromSigned(3), false, null, token) == null &&
            await monitor.WriteAsync(count, null, true, 1, token) == null &&
            await monitor.WriteAsync(count, LiveScalar.FromBoolean(true), false, 5, token) == null, "USB assignment failed.");
        await monitor.PollAsync(visible, false, token);
        await monitor.PollAsync(visible, false, token);
        Check(monitor.Value(manual) == LiveScalar.FromBoolean(true) && monitor.Value(gain) == LiveScalar.FromSingle(2.5f) &&
            monitor.Value(pre) == LiveScalar.FromSigned(13000) && monitor.Value(acc) == LiveScalar.FromSigned(250) &&
            monitor.Value(count) == LiveScalar.FromSigned(33), "Readback of USB assignments failed.");

        // Every switch in a bank reads the same word. Keep its confirmed bits on
        // screen, but never use that display value for editing or copying.
        LiveScalar? Display(ushort id) => monitor.Value(id, forDisplay: true);
        ushort[] bank = [manual, count];
        await monitor.PollAsync(bank, false, token);
        await monitor.PollAsync(bank, false, token);
        Check(await monitor.WriteAsync(count, null, true, 3, token) == null &&
            monitor.Value(count) == null && Display(count) == LiveScalar.FromSigned(33),
            "A bit write blanked the bank or exposed unconfirmed data to an editor.");
        // Reordering the same visible tags must not replace the watch groups.
        await monitor.PollAsync([count, manual], false, token);
        Check(monitor.Value(count) == LiveScalar.FromSigned(41) && Display(count) == monitor.Value(count) &&
            Display(manual) == LiveScalar.FromBoolean(true), "The written word did not get priority readback.");
        Check(await monitor.WriteAsync(count, null, true, 3, token) == null &&
            await monitor.WriteAsync(manual, null, true, null, token) == null &&
            await monitor.WriteAsync(count, null, true, 0, token) == null &&
            Display(count) == LiveScalar.FromSigned(41) && Display(manual) == LiveScalar.FromBoolean(true),
            "Repeated toggles guessed the result instead of preserving the last sample.");
        await monitor.PollAsync(bank, false, token);
        Check(monitor.Value(manual) == LiveScalar.FromBoolean(false) && monitor.Value(count) == null &&
            Display(count) == LiveScalar.FromSigned(41), "Priority readback starved the regular poll.");
        await monitor.PollAsync(bank, false, token);
        Check(monitor.Value(count) == LiveScalar.FromSigned(32), "The bank missed the combined readback.");
        Check(await monitor.WriteAsync(count, null, true, 0, token) == null, "Final toggle failed.");
        Check(await monitor.SetModeAsync(SimulatorMode.Run, token) == null && monitor.Mode == SimulatorMode.Run,
            "Run was not acknowledged.");
        Check(Display(count) == null, "A pending display value survived a mode change.");
        Check(await monitor.SetButtonAsync(button, true, 234, default, token) == null, "Press failed.");
        await monitor.PollAsync([button], false, token);
        Check(monitor.Value(button) == LiveScalar.FromBoolean(true), "Button failed to latch.");
        var busy = monitor.PollAsync([button], false, token);
        Check(await monitor.SetButtonAsync(button, false, 234, default, token) == null, "Release failed.");
        Check(Display(button) != LiveScalar.FromBoolean(true), "A released button still showed its earlier held value.");
        await busy;
        await monitor.PollAsync([button], false, token);
        Check(monitor.Value(button) == LiveScalar.FromBoolean(false), "Button remained pressed.");

        // Lose a reply while another command waits for the serial link. Only
        // the dispatched command has an unknown outcome. Never send the next.
        var lost = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        serial.PendingRead = lost.Task;
        var unconfirmed = monitor.WriteAsync(manual, null, true, null, token);
        using var released = new CancellationTokenSource();
        var renew = monitor.SetButtonAsync(button, true, 235, released.Token, token);
        released.Cancel();
        try { await renew; throw new InvalidOperationException("Sent a canceled button press."); }
        catch (OperationCanceledException) when (released.IsCancellationRequested) { }
        var queued = monitor.SetModeAsync(SimulatorMode.Stop, token);
        lost.SetResult(0);
        try { await unconfirmed; throw new InvalidOperationException("Lost reply accepted."); }
        catch (EndOfStreamException) { }
        Check(monitor.Closed.IsCancellationRequested && (await queued)?.Contains("not sent") == true,
            "Lost confirmation allowed another command or reported it as sent.");

        // If this boot cannot persist an epoch, the editor must still be able
        // to verify the build and poll both public and private slots.
        if (!rbp.RbpStandardTcp && !rbp.RbpSecureTcp)
        {
            var failedStorage = new SerialHarness(firmware);
            failedStorage.Simulate("storageFailure");
            using var reader = await RbpEditorMonitor.OpenAsync(rbp, project.Id,
                (client, ct) => client.OpenAsync(failedStorage, ct), token, usb: true);
            Check(!reader.CanWrite && !reader.CanSetMode && !reader.CanPress &&
                await reader.WriteAsync(manual, null, true, null, token) != null &&
                await reader.SetModeAsync(SimulatorMode.Stop, token) != null &&
                await reader.SetButtonAsync(button, true, 1, default, token) != null,
                "The editor enabled controls after a storage failure.");
            await reader.PollAsync(visible, false, token);
            await reader.PollAsync(visible, false, token);
            Check(reader.Mode == SimulatorMode.Run && reader.Value(manual) == LiveScalar.FromBoolean(false) &&
                reader.Value(count) == LiveScalar.FromSigned(0), "Read-only fallback lost monitoring.");
        }
        Console.WriteLine("PASS RBP USB editor writes, protected values, Run/Stop, button release and command serialization");
    }

    internal static async Task CheckAsync(string firmware, LadderProject project, NativeLadderBuild rbp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;

        // Only the sense of the private rung contact changes. All public names, keys,
        // slots and types still match, so only the build ID can catch this mismatch.
        var changed = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var elements = changed.Routines[0].Rungs[^1].Body.Elements;
        var contact = (Instruction)elements[0];
        Check(contact.Definition == "XIC", "Unexpected private test rung.");
        elements[0] = new Instruction { Id = contact.Id, Definition = "XIO", Operands = contact.Operands };
        var different = NativeLadderCompiler.Compile(changed);
        Check(changed.Id == project.Id && different.RbpCatalogId == rbp.RbpCatalogId &&
            different.BuildId != rbp.BuildId, "A rung-only edit must change the build without changing the catalog.");
        await RejectAsync(different, project.Id, "different build");
        await RejectAsync(rbp, Guid.NewGuid(), "project or tag catalog");
        await RejectAsync(rbp with { RbpCatalogId = Guid.NewGuid() }, project.Id, "project or tag catalog");
        await RejectAsync(rbp with { RbpPublishedTags = rbp.RbpPublishedTags.Skip(1).ToArray() },
            project.Id, "directory");
        await RejectAsync(rbp, project.Id, "controller identity", expectedDevice: new string('a', 32));

        var serial = new SerialHarness(firmware); // Owned by the verified connection.
        using var monitor = await RbpEditorMonitor.OpenAsync(rbp, project.Id, (client, ct) => client.OpenAsync(serial, ct), token);
        Check(monitor.Mode == SimulatorMode.Run && monitor.Scan > 0 && monitor.Peer.SupportsBuildId &&
            monitor.CanWrite && monitor.CanSetMode && !monitor.CanPress && !monitor.CanUpload,
            "The editor did not receive initial controller status.");
        var green = rbp.Watches.Single(tag => tag.Name == "Output.Green").Id;
        var offset = rbp.Watches.Single(tag => tag.Name == "Global.Offset").Id;
        // Lite's REAL uses the longest path that can fit in a BROWSE reply.
        var gain = rbp.Watches.Single(tag => tag.Type.Kind == ValueKind.Real).Id;
        var privateTag = rbp.RbpEngineeringWatches.Single(w => w.RoutineId == project.Routines[0].Id);
        var system = rbp.RbpEngineeringWatches.Where(w => w.Binding.TagId == Catalog.SystemTag.Id).ToArray();
        var scanTime = system.Single(w => w.Type.Kind == ValueKind.SignedInteger).Id;
        Check(system.Length == 4 && rbp.Watches.All(w => w.Id != privateTag.Id && system.All(s => s.Id != w.Id)),
            "Private or System slot overlaps a published tag.");
        ushort[] visible = [privateTag.Id, offset, gain, green, .. system.Select(w => w.Id)];
        Check(visible.All(id => monitor.Value(id) is null), "Fresh session exposed uninitialized samples.");
        await monitor.PollAsync(visible, false, token);
        Check(monitor.Value(offset) == LiveScalar.FromSigned(int.MinValue) && monitor.Value(gain) == LiveScalar.FromSingle(-1.25f)
            && monitor.Value(green) is { Kind: ValueKind.Boolean } && monitor.Value(privateTag.Id) == null,
            "Public polling or engineering isolation failed.");
        await monitor.PollAsync(visible, false, token);
        Check(monitor.Value(privateTag.Id) is { Kind: ValueKind.Boolean } &&
            monitor.Value(scanTime) == LiveScalar.FromSigned(17) && system.All(s => monitor.Value(s.Id)?.Kind == s.Type.Kind),
            "The editor did not read the private BOOL and System fields over USB.");

        // Firmware without a native OnTime slot reports uptime through STATUS.
        await monitor.PollAsync([scanTime], false, token, watchUptime: true);
        Check(monitor.StatusUptime == null && monitor.Value(scanTime) != null, "STATUS displaced an engineering read.");
        await monitor.PollAsync([scanTime], false, token, watchUptime: true);
        Check(monitor.StatusUptime is { Kind: ValueKind.UnsignedInteger, Unsigned: > 0 } &&
            monitor.Value(scanTime) != null, "Missing uptime on the four-field System profile.");

        // Replacing a group must discard previous values and deliver a full baseline.
        ushort[] single = [gain];
        serial.SetScalar(gain, BitConverter.SingleToUInt32Bits(3.5f));
        await monitor.PollAsync(single, false, token);
        Check(monitor.StatusUptime == null && monitor.Value(gain) == LiveScalar.FromSingle(3.5f) &&
            visible.Where(id => id != gain).All(id => monitor.Value(id) == null), "Visible-set replacement leaked values.");
        Check(await monitor.WriteAsync(gain, LiveScalar.FromSingle(2), false, null, token) == null &&
            monitor.Value(gain) == null && monitor.Value(gain, forDisplay: true) == LiveScalar.FromSingle(3.5f),
            "Writing a REAL lost the confirmed display sample.");
        serial.SetScalar(gain, BitConverter.SingleToUInt32Bits(float.NaN));
        await monitor.PollAsync(single, false, token);
        Check(monitor.Value(gain, forDisplay: true) == null, "Bad quality retained an old REAL sample.");
        serial.SetScalar(gain, BitConverter.SingleToUInt32Bits(-1.25f));
        await monitor.PollAsync(single, false, token);
        Check(monitor.Value(gain) == LiveScalar.FromSingle(-1.25f), "REAL changes did not resume after bad quality.");
        Check(await monitor.WriteAsync(gain, LiveScalar.FromSingle(-1.25f), false, null, token) == null &&
            monitor.Value(gain, forDisplay: true) == LiveScalar.FromSingle(-1.25f), "Missing pending REAL sample.");
        await Task.Delay(monitor.Peer.PollMs * 3 + 100, token);
        Check(monitor.Value(gain, forDisplay: true) == null, "A stale sample was shown while polling was stalled.");
        await monitor.PollAsync(single, false, token);
        Check(monitor.Value(gain) == LiveScalar.FromSingle(-1.25f), "Polling did not refresh the baseline.");
        single[0] = offset; // The UI is free to reuse its visible-slot buffer between polls.
        await monitor.PollAsync(single, false, token);
        Check(monitor.Value(gain) == null && monitor.Value(offset) == LiveScalar.FromSigned(int.MinValue),
            "Changing the caller's visible-slot buffer reused the prior watch group.");

        // Three public groups on Mega or five ordinary READs on Lite, plus one private request.
        var all = rbp.Watches.Concat(rbp.RbpEngineeringWatches).Select(w => w.Id).ToArray();
        int polls = IsLite(project.Target) ? 6 : 4;
        for (int i = 0; i < polls; i++) await monitor.PollAsync(all, false, token);
        Check(all.All(id => monitor.Value(id) != null), "A visible group was skipped during the sweep.");
        uint scan = monitor.Scan;
        await monitor.PollAsync([], true, token);
        Check(monitor.Diagnostics is { PeakScanUs: 17, Overruns: 0, BadFrames: 0, PartialTimeouts: 0 } &&
            all.All(id => monitor.Value(id) == null), "Diagnostics or empty selection failed.");
        await monitor.PollAsync([], false, token);
        Check(monitor.Scan > scan && monitor.Mode == SimulatorMode.Run, "Idle status polling stopped after diagnostics.");
        Console.WriteLine("PASS RBP editor identity, private and System reads, visible watches, quality, freshness and diagnostics");

        async Task RejectAsync(NativeLadderBuild expected, Guid projectId, string reason, string? expectedDevice = null)
        {
            try
            {
                using var wrong = await RbpEditorMonitor.OpenAsync(expected, projectId,
                    (client, ct) => client.OpenAsync(new SerialHarness(firmware), ct), token, expectedDevice);
            }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase)) { return; }
            throw new InvalidOperationException($"The editor accepted a mismatched {reason}.");
        }
    }
}
