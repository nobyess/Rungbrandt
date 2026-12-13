# Regression checks

From the repository root, run the checks with the .NET 10 SDK.

```powershell
dotnet run --project tests/LadderEditor.RegressionTests
```

The runner checks project and target round-trips, save and undo snapshots, legacy import, simulator online edits, operand picker rules, cross-routine diagnostics, integer analog mappings, build and download artifacts, and ESP32 preflight. It reports each check and exits with a failure status if any check fails.

It also loads the same embedded projects as **Help → Examples** and runs them in the simulator. The checks exercise the traffic light cycle, Car Wash Sequencer controls, batch counting and reset, and the fan proof alarm.

Instruction checks cover SEQ instance state, stepping, reset and loop behavior, plus OSF startup, release pulses, shared-word bits and online rebinding. MOD, ABS and SCP checks include signed results, reversed and extrapolated ranges, live limits, rounding, and fault handling.

## Arduino tool discovery

Run the desktop tool discovery checks on Windows or Linux with the .NET 10 SDK.

```sh
dotnet run --project tests/LadderEditor.ToolchainTests
```

The runner uses temporary copies of its own executable to simulate multiple Arduino CLI installations. It checks configuration paths with spaces, board and core discovery, missing tools, selection priority, build identity, settings persistence and cancellation. A counting provider verifies that startup and Arduino Setup and Add Target share discovery, target status reads run no commands, and a fresh build check takes precedence over late discovery results. The fake CLI also records a simulated upload and checks that a configuration change blocks reuse of a previous build. This suite requires no Arduino software, attached controller or desktop session. CI runs both .NET suites on Windows and Linux.

To compile a generated sketch with your installed Arduino CLI, run any of these optional checks. Each uses your local Arduino configuration and requires the corresponding board package.

```sh
dotnet run --project tests/LadderEditor.ToolchainTests -- --nano
dotnet run --project tests/LadderEditor.ToolchainTests -- --avr
dotnet run --project tests/LadderEditor.ToolchainTests -- --esp32
dotnet run --project tests/LadderEditor.ToolchainTests -- --c3 --s3
```

These checks compile the Nano Supply Fan sample in a temporary directory. `--avr` covers five AVR designs plus the saved RobotDyn profile, including high-numbered Mega pins. `--esp32` compiles all five classic ESP32 designs using their own Arduino board settings and checks the generated firmware files. Use `--c3` for the three C3 designs and `--s3` for the four S3 designs. To test one profile, specify its ID, for example `--board=esp32-s3-supermini-fh4r2`. The checks remap I/O in memory as needed. They never connect to a board or upload firmware.

## Optional firmware checks

Run the optional firmware checks with GCC or Clang on your path. Set `CC` and `CXX` to override the default `gcc` and `g++` executables.

```powershell
dotnet run --project tests/LadderEditor.RegressionTests -- --firmware
```

This builds the portable ESP32 VM, image decoder, and package reader with the host C compiler in a temporary directory. It generates both a raw program and an archive from the .NET compiler, loads each with the C decoder, and exercises a scan using simulated pins. The host C++ checks run generated Nano and ESP32 native sketches to verify variable array reads and writes, timer and one-shot state, and fault outputs. They also exercise SEQ, OSF, MOD, ABS and SCP in both arithmetic modes.
