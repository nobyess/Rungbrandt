namespace LadderEditor.Core;

public static partial class NativeMonitorAdapter
{
    public const byte SyncFirst = 0x4c;
    public const byte SyncSecond = 0x50;
    public const int MaximumFrame = 128;
    public const int MaximumValues = 8;
    public const int LegacyVersion = 3;
    public const int RunStopVersion = 4;
    public const int SystemTagsVersion = 5;
    public const int ProjectArchiveVersion = 6;
    public const int DiagnosticsVersion = 7;
    public const int Version = DiagnosticsVersion;
    public const int MaximumProjectChunk = 96;
    public const int Identify = 0;
    public const int ReadValues = 1;
    public const int WriteValue = 2;
    public const int ButtonLease = 3;
    public const int SetMode = 4;
    public const int ReadProject = 5;
    public const int ReadDiagnostics = 6;
    public const int ModeStop = 0;
    public const int ModeRun = 1;
    public const int ModeFault = 2;
    public const int SetValue = 0;
    public const int ToggleValue = 1;
    public const int SetBit = 2;
    public const int ToggleBit = 3;
    public const int WriteAccepted = 0;
    public const int WriteUnavailable = 1;
    public const int WriteInvalid = 2;
    public const int WriteFaulted = 3;

    // Fixed-size CBOR arrays only. USB frame: sync bytes, uint8 length, CBOR payload.
    // Requests: [sequence, command, ...arguments]. Replies: [sequence, command, mode, scans, payload].
    // Write requests: [sequence, WriteValue, slot, operation, raw, optional bit]. Raw is a uint32 bit pattern.
    // Button requests: [sequence, ButtonLease, slot, held as 0 or 1, nonzero lease ID].
    // Mode requests: [sequence, SetMode, ModeStop or ModeRun].
    // Identify returns [version, build ID, archive bytes]. ReadProject uses the existing transmit
    // buffer for a byte string starting at the requested archive offset.
    // ReadDiagnostics returns [uptime ms, peak scan us, max monitor gap ms, overruns, partial frame timeouts].
    internal static string Source(bool hasButtons, bool network = false, bool projectArchive = false) => network
        ? "#ifdef ARDUINO_ARCH_ESP32\n" + FrameSource(hasButtons, true, projectArchive) +
            "\n#else\n" + FrameSource(hasButtons, false, projectArchive) + "\n#endif"
        : FrameSource(hasButtons, false, projectArchive);

    private static string FrameSource(bool hasButtons, bool network, bool projectArchive) => $$"""

        {{(network ? NetworkFrames : SerialFrame)}}

        static_assert(sizeof(plcMonitorBuildId) == 65, "Monitor build ID must contain 64 hex characters");
        static_assert(sizeof(plcMonitorRx) >= 6 + {{MaximumValues}} * 3, "Read request exceeds monitor buffer");
        static_assert(sizeof(plcMonitorRx) >= 16, "Write request exceeds monitor buffer");
        static_assert({{MaximumFrame}} >= 12 + {{MaximumValues}} * 11, "Read reply exceeds monitor buffer");

        static bool plcMonitorTakeWord(uint8_t& cursor, uint16_t& result) {
          if (cursor >= plcMonitorRxLength) return false;
          const uint8_t head = plcMonitorRx[cursor++];
          if (head < 24) {
            result = head;
            return true;
          }
          const uint8_t width = head == 24 ? 1 : head == 25 ? 2 : 0;
          if (!width || cursor + width > plcMonitorRxLength) return false;
          result = plcMonitorRx[cursor++];
          if (width == 2) result = (uint16_t)(result << 8) | plcMonitorRx[cursor++];
          return true;
        }

        static bool plcMonitorTakeDword(uint8_t& cursor, uint32_t& result) {
          if (cursor >= plcMonitorRxLength) return false;
          const uint8_t head = plcMonitorRx[cursor++];
          if (head < 24) {
            result = head;
            return true;
          }
          const uint8_t width = head == 24 ? 1 : head == 25 ? 2 : head == 26 ? 4 : 0;
          if (!width || cursor + width > plcMonitorRxLength) return false;
          result = 0;
          for (uint8_t i = 0; i < width; ++i) result = (result << 8) | plcMonitorRx[cursor++];
          return true;
        }

        static uint8_t plcMonitorAcceptWrite(uint8_t cursor) {
          uint16_t slot, operation;
          uint32_t raw;
          if (!plcMonitorTakeWord(cursor, slot) || !plcMonitorTakeWord(cursor, operation) ||
              operation > {{ToggleBit}} || !plcMonitorTakeDword(cursor, raw)) return {{WriteInvalid}};
          const bool bitOperation = operation == {{SetBit}} || operation == {{ToggleBit}};
          uint16_t bit = 0;
          if (bitOperation && (!plcMonitorTakeWord(cursor, bit) || bit >= 32)) return {{WriteInvalid}};
          if (plcMonitorRx[0] != (bitOperation ? 0x86 : 0x85) || cursor != plcMonitorRxLength) return {{WriteInvalid}};
          if (plcFaulted) return {{WriteFaulted}};
          // The scan loop polls {{(network ? "the monitor" : "USB")}} between scans. Complete the write before acknowledging it.
          return plcMonitorWriteValue(slot, operation, raw, (uint8_t)bit);
        }

        static uint8_t plcMonitorAcceptMode(uint8_t cursor) {
          uint16_t mode;
          if (plcMonitorRx[0] != 0x83 || !plcMonitorTakeWord(cursor, mode) ||
              mode > {{ModeRun}} || cursor != plcMonitorRxLength) return {{WriteInvalid}};
          return plcMonitorSetMode((uint8_t)mode);
        }
        {{(hasButtons ? ButtonRequestHandler : "")}}

        static void plcMonitorPut(uint8_t byteValue) {
          plcMonitorTx[plcMonitorTxCount++] = byteValue;
        }

        static void plcMonitorPutUInt(uint64_t number) {
          if (number < 24) {
            plcMonitorPut((uint8_t)number);
            return;
          }
          const uint8_t width = number <= UINT8_MAX ? 1 : number <= UINT16_MAX ? 2 : number <= UINT32_MAX ? 4 : 8;
          plcMonitorPut(width == 1 ? 24 : width == 2 ? 25 : width == 4 ? 26 : 27);
          for (uint8_t remaining = width; remaining; --remaining)
            plcMonitorPut((uint8_t)(number >> ((remaining - 1) * 8)));
        }

        static void plcMonitorRespond() {
          uint8_t cursor = 1;
          uint16_t sequence, command;
          if (!plcMonitorTakeWord(cursor, sequence) || !plcMonitorTakeWord(cursor, command)) return;
          const bool update = command == {{WriteValue}} || command == {{SetMode}}{{(hasButtons ? $" || command == {ButtonLease}" : "")}};

          uint16_t slots[{{MaximumValues}}];
          uint8_t count = 0;
          uint8_t updateResult = 0;{{(projectArchive ? "\n  uint32_t projectOffset = 0;" : "")}}
          if (command == {{Identify}} || command == {{ReadDiagnostics}}) {
            if (plcMonitorRx[0] != 0x82) return;
          } else if (command == {{ReadValues}}) {
            if (plcMonitorRx[0] != 0x83 || cursor >= plcMonitorRxLength) return;
            const uint8_t list = plcMonitorRx[cursor++];
            if (list < 0x80 || list > 0x80 + {{MaximumValues}}) return;
            count = list - 0x80;
            for (uint8_t i = 0; i < count; ++i)
              if (!plcMonitorTakeWord(cursor, slots[i])) return;
          }{{(projectArchive ? ProjectRequest : "")}} else if (update) {
            if (command == {{SetMode}}) updateResult = plcMonitorAcceptMode(cursor);
            else updateResult = {{(hasButtons ? $"command == {ButtonLease} ? plcMonitorAcceptButton(cursor) : " : "")}}plcMonitorAcceptWrite(cursor);
          } else {
            return;
          }
          if (!update && cursor != plcMonitorRxLength) return;

          plcMonitorTxOffset = plcMonitorTxCount = 0;
          plcMonitorPut({{SyncFirst}});
          plcMonitorPut({{SyncSecond}});
          plcMonitorPut(0);
          plcMonitorPut(0x85);
          plcMonitorPutUInt(sequence);
          plcMonitorPut((uint8_t)command);
          plcMonitorPut(plcFaulted ? {{ModeFault}} : (plcRunning ? {{ModeRun}} : {{ModeStop}}));
          plcMonitorPutUInt(plcScans);

          if (command == {{Identify}}) {
            plcMonitorPut(0x83);
            plcMonitorPut({{Version}});
            plcMonitorPut(0x78);
            plcMonitorPut(64);
            for (uint8_t i = 0; i < 64; ++i) plcMonitorPut(pgm_read_byte(plcMonitorBuildId + i));
            plcMonitorPutUInt({{(projectArchive ? "plcMonitorProjectBytes" : "0")}});
          } else if (command == {{ReadDiagnostics}}) {
            plcMonitorPut(0x85);
            plcMonitorPutUInt(millis());
            plcMonitorPutUInt(plcPeakScanUs);
            plcMonitorPutUInt(plcMaxMonitorGapMs);
            plcMonitorPutUInt(plcScanOverruns);
            plcMonitorPutUInt(plcPartialFrameTimeouts);
          }{{(projectArchive ? ProjectResponse : "")}} else if (update) {
            plcMonitorPut(updateResult);
          } else {
            plcMonitorPut(0x80 + count);
            for (uint8_t i = 0; i < count; ++i) {
              uint8_t kind;
              uint64_t raw;
              if (!plcMonitorValue(slots[i], kind, raw)) {
                plcMonitorPut(0xf6);
                continue;
              }
              plcMonitorPut(0x82);
              plcMonitorPut(kind);
              plcMonitorPutUInt(raw);
            }
          }
          plcMonitorTx[2] = plcMonitorTxCount - 3;
        }

        static void plcMonitorFlush() {
          const int available = {{(network ? "plcMonitorAvailableForWrite()" : "Serial.availableForWrite()")}};
          if (available <= 0) return;
          uint8_t count = plcMonitorTxCount - plcMonitorTxOffset;{{(network ? "" : "\n  if (count > 24) count = 24;")}}
          if (count > available) count = (uint8_t)available;
          plcMonitorTxOffset += {{(network ? "plcMonitorSend" : "Serial.write")}}(plcMonitorTx + plcMonitorTxOffset, count);
        }

        static void plcMonitorPoll{{(network ? "Frame" : "")}}() {
          if (plcMonitorTxOffset != plcMonitorTxCount) {
            plcMonitorFlush();
            return;
          }
          if (plcMonitorRxState && (uint32_t)(millis() - plcMonitorRxAt) > 250) {
            plcMonitorRxState = 0;
            if (plcPartialFrameTimeouts < UINT32_MAX) ++plcPartialFrameTimeouts;
          }
          for (uint8_t budget = 0; budget < sizeof(plcMonitorRx) + 3; ++budget) {
            const int received = {{(network ? "plcMonitorRead()" : "Serial.read()")}};
            {{(network ? "if (received == -2) continue;\n    " : "")}}if (received < 0) break;
            const uint8_t octet = (uint8_t)received;
            switch (plcMonitorRxState) {
              case 0: plcMonitorRxState = octet == {{SyncFirst}} ? 1 : 0; break;
              case 1: plcMonitorRxState = octet == {{SyncSecond}} ? 2 : octet == {{SyncFirst}} ? 1 : 0; break;
              case 2:
                if (octet && octet <= sizeof(plcMonitorRx)) {
                  plcMonitorRxLength = octet;
                  plcMonitorRxCount = 0;
                  plcMonitorRxState = 3;
                } else plcMonitorRxState = octet == {{SyncFirst}} ? 1 : 0;
                break;
              case 3:
                plcMonitorRx[plcMonitorRxCount++] = octet;
                if (plcMonitorRxCount == plcMonitorRxLength) {
                  plcMonitorRxState = 0;
                  plcMonitorRespond();
                  if (plcMonitorTxOffset != plcMonitorTxCount) plcMonitorFlush();
                  return;
                }
                break;
            }
            if (plcMonitorRxState) plcMonitorRxAt = millis();
          }
        }{{(network ? "\n\n" + NetworkTransport : "")}}
        """;

    private static readonly string ProjectRequest = $$"""
         else if (command == {{ReadProject}}) {
            if (plcMonitorRx[0] != 0x83 || !plcMonitorTakeDword(cursor, projectOffset)) return;
          }
        """;

    private static readonly string ProjectResponse = $$"""
         else if (command == {{ReadProject}}) {
            static_assert({{MaximumFrame}} >= 16 + {{MaximumProjectChunk}}, "Project reply exceeds monitor buffer");
            const uint32_t available = projectOffset < plcMonitorProjectBytes
                ? plcMonitorProjectBytes - projectOffset : 0;
            const uint8_t size = available > {{MaximumProjectChunk}} ? {{MaximumProjectChunk}} : static_cast<uint8_t>(available);
            if (size < 24) plcMonitorPut(0x40 + size);
            else {
              plcMonitorPut(0x58);
              plcMonitorPut(size);
            }
            for (uint8_t i = 0; i < size; ++i) plcMonitorPut(plcMonitorProjectByte(projectOffset + i));
          }
        """;

    private static readonly string SerialFrame = $$"""
        static uint8_t plcMonitorRx[32];
        static uint8_t plcMonitorTx[{{MaximumFrame}} + 3];
        static uint8_t plcMonitorRxLength, plcMonitorRxCount, plcMonitorRxState;
        static uint8_t plcMonitorTxCount, plcMonitorTxOffset;
        static uint32_t plcMonitorRxAt;
        """;

    private static readonly string ButtonRequestHandler = $$"""

        static uint8_t plcMonitorAcceptButton(uint8_t cursor) {
          uint16_t slot, held;
          uint32_t lease;
          if (plcMonitorRx[0] != 0x85 || !plcMonitorTakeWord(cursor, slot) ||
              !plcMonitorTakeWord(cursor, held) || held > 1 || !plcMonitorTakeDword(cursor, lease) ||
              lease == 0 || cursor != plcMonitorRxLength) return {{WriteInvalid}};
          return plcSetButtonLease(slot, held != 0, lease);
        }
        """;
}
