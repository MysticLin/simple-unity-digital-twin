# Measurement notes

How the numbers reported in the thesis were produced. Kept here so that a reader can
check what each figure does and does not mean.

## 1. Sync deviation ("0.00°" when static)

`unity/DogBenchmark.cs` computes, per leg:

```csharp
actual[i] = Quaternion.Angle(_restLocal[i], legs[i].localRotation);
error[i]  = actual[i] - Mathf.Abs(phi[i]);     // phi = legs[i] + trims[i] - 90
```

Consequences a reader must keep in mind:

- Both sides are in the **commanded** space. The device exposes the servo *command*
  angle, not a measured joint angle; this robot has no encoders and no IMU.
- The metric is **unsigned**: a leg that rotates the wrong way by 30° still scores ~0.
- The first 20 frames after subscribing are discarded (`warmupFrames = 20`) because the
  interpolation is still catching up from the rest pose.
- In the static case both `actual` and `|phi|` are zero, so the deviation is identically
  0.00°. **This shows the client interpolation has no steady-state error; it does not
  measure agreement between the model and the physical robot.**

## 2. Round-trip latency

`SendPing()` records a local monotonic timestamp in `_pingSentMs` and enqueues a ping.
`HandlePong()` subtracts it from the local clock when the reply reaches the main thread.
The `t` field echoed by the device is currently **not** parsed.

Therefore the reported RTT includes:

- outbound wait in the send thread (`Task.Delay(10)` when idle),
- device handling,
- inbound wait for the next `Update()` (up to one frame, 33 ms at 30 FPS).

The "one-way" column in the thesis is `mean RTT / 2` and is only an order-of-magnitude
indicator, not a physical symmetric radio delay.

## 3. Telemetry receive rate

Computed as (valid frames) / (sampling duration). The firmware scheduler uses
`vTaskDelay(pdMS_TO_TICKS(50))`, a *relative* delay, so the effective period is 50 ms plus
the loop body's execution time. Measured 18.9–19.2 Hz against a 20 Hz target.

## 4. What was not measured

- Physical joint angles (no external goniometer, no encoders).
- Distance / interference sweeps: all runs at ~1 m over a 2.4 GHz home Wi-Fi.
- Repetition: one 60 s run per condition; no standard deviation is reported.
