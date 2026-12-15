# Read-only ESP32 Wi-Fi bench

For the editor and Explorer workflow on an isolated test network, see [Standard TCP on ESP32](rbp-preview.md#standard-tcp-on-esp32). This page covers the separate mutual TLS 1.2 test firmware.

This experiment lets two independent RBP readers watch **Traffic Light Sequencer** over Wi-Fi. The console pairs the readers over USB, deliberately reconnects one of them and checks the lights against the timer. It runs separately from the desktop editor and RBP Explorer.

Use a **38-pin ESP32 DevKitC-32 with 4 MB of flash**, a USB data cable, and no external wiring. The generator rejects assigned pins. Use a trusted 2.4 GHz WPA2 network that allows the PC to reach the ESP32 directly. The PC can use Ethernet. Leave the board on USB during the test.

## Build the sketch

From the repository root, with the .NET 10 SDK and Arduino CLI configured for the Espressif ESP32 Arduino core, run the following commands. The example uses the 4 MB default partition scheme on Arduino ESP32 3.3.12.

```sh
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --sketch artifacts/esp32-bench/RbpBench
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default --output-dir artifacts/esp32-bench/image artifacts/esp32-bench/RbpBench
```

**Uploading replaces the current sketch.** Check the USB port with `arduino-cli board list`. Substitute your board's port for `COM3` throughout. Close other serial monitors first.

```sh
arduino-cli upload --port COM3 --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default --input-dir artifacts/esp32-bench/image artifacts/esp32-bench/RbpBench
dotnet run --project tools/RbpEsp32Bench -- --port COM3 --tls12-bench --preflight
```

Preflight sends temporary certificates and test data through USB. A zero port tells the board to check the packet and TLS configuration, then shut the radio down without joining a network.

## Run the test

```sh
dotnet run --project tools/RbpEsp32Bench -- --port COM3 --tls12-bench --seconds 60
```

Enter the Wi-Fi name and password at the local prompts. Both inputs are masked. The console reads the acquired IPv4 address over USB and connects directly to TCP port 49443. Use `--log PATH` to append test results, including the board's LAN address and counters. Keep that log local.

1. Reader A identifies the controller and browses the eight tags. The console checks that a wrong server pin and an unpaired client fail.
2. A and B watch the same tags in opposite orders using group zero. Each session has four groups of 16 items and a 125 ms minimum polling interval. Each snapshot must match the expected lamp state for the timer value. Poll starts are timed on the PC, so consecutive replies can cover the same 20 ms scan. The test counts repeats and rejects changing data within a scan, backward movement or a repeat that persists for 500 ms.
3. B disconnects halfway through, rechecks the saved tag keys and resumes. A keeps polling. The console reports timing, stale values, errors and scan overruns.
4. The console resets the board and waits for the USB ready signal. The test sketch stays installed. A reset clears its volatile pairing and Wi-Fi settings. Press **EN** or remove USB power if the console exits unexpectedly.

## Transport boundaries

Normal downloads and the simulator are unchanged. The [RBP network binding](rbp-v1.md#links-and-trust) and the independent client default to mutual TLS 1.3. The bench explicitly selects **TLS 1.2 only**, with ECDHE-ECDSA and AES-128-GCM. The stock ESP32 libraries checked for this experiment have TLS 1.3 disabled. Neither side tries a different protocol or opens a plaintext listener on failure.

The trusted USB host generates a temporary P-256 authority and one-hour certificates. It sends the board its own certificate and key, the authority certificate, two client certificate fingerprints and UTC time. The board checks the chain, client role, validity and exact SHA-256 pins. It uses the elapsed hardware clock to advance time. Each client verifies the server's certificate pin, validity and role. The board identity is derived from its factory MAC and is independent of the certificate and project. Only the paired certificates grant access.

The client private keys stay on the PC. Windows uses temporary named keys for Schannel during the run. No CA is installed. Wi-Fi credentials go over the local USB cable. They stay out of the ladder project, sketch, command line and log. The firmware disables persistent Wi-Fi configuration. New sessions require fresh USB setup after reset. Keep USB under your control and use this profile only for bench testing.

The USB-powered test disables modem sleep to reduce polling latency. One task listens for connections. Each of the two client slots has a separate network task, TLS configuration, key context, replay buffer and watch state. An established reader has priority over a new handshake. The scan task processes at most one complete request per turn, alternating clients. The service exposes no tag writes, mode control, program transfer or legacy TCP monitor. The test covers Wi-Fi station mode on the ESP32. Wired ESP32 interfaces and production provisioning are outside this experiment.
