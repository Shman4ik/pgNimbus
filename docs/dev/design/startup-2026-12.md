# Startup: what the first frame costs (2026-12)

Why this was looked at: the release chart showed NativeAOT startup at about
160 ms up to v0.7.5 and about 200 ms from v0.9.0, and memory at the first frame
5.5 MB higher in v1.5.0 than in v1.4.1.

All numbers below come from one machine: NativeAOT linux-x64 builds made with one
SDK, launched in random order under Xvfb, on four CPU threads shared with
PostgreSQL. They are medians of `PGNIMBUS_STARTUP_PROBE`. CPU is user plus system
time of the whole process.

## Was there a step between v0.7.5 and v0.9.0?

Not in the code. Same machine, 40 to 50 launches each:

| Version | First frame | CPU | Memory |
|---|---:|---:|---:|
| v0.7.5 | 173 ms | 166 ms | 160.7 MB |
| v0.8.0 | 173 ms | 171 ms | 161.2 MB |
| v0.9.0 | 171 ms | 170 ms | 162.6 MB |
| v1.4.1 | 200 ms | 232 ms | 176.9 MB |
| v1.5.0 | 198 ms | 211 ms | 181.5 MB |

Five more runs (15 to 50 launches) gave differences between v0.7.5 and v0.9.0 of −5 to +10 ms, in both
directions. So there was no commit to look for. What did change at v0.7.6 is how
CI measures: the benchmark job started to use the binary another job had built
(905d846). Building v0.9.0 both ways made no difference here. The CI logs of July
have expired, so what moved on the runner is not known.

A median of seven launches can move by 20 ms with no change in the code. On Linux
without a GPU, Avalonia allocates a software framebuffer and reports it to the GC
(`UnmanagedBlob` calls `GC.AddMemoryPressure`). Some launches then stop for a
blocking collection of 16 to 21 ms just before the first frame, and some don't.
A version where this happens in half of the launches is at the edge between the two
values. Compare two versions on one machine, interleaved, with 30 launches or more.

The real growth is later, between v0.9.0 and v1.4.1: about 30 ms and 60 ms of CPU,
over six months of features. Avalonia 12.2.1 took 20 ms of that CPU back.

## Where did 5 MB between v1.4.1 and v1.5.0 come from?

From Avalonia 12.1.6 → 12.2.1. Each package was changed alone on v1.4.1:

| Build | Memory at first frame |
|---|---:|
| v1.4.1 | 179.8 MB |
| v1.4.1 with Npgsql 11.0.0 | 179.8 MB |
| v1.4.1 with Avalonia 12.2.1 | 184.3 MB |
| v1.5.0 | 184.4 MB |

About 2.6 MB of it is more of the executable's own read-only data mapped in, which
the OS can drop; the managed heap is about the same size. Nothing to fix here.

In this setup 60 MB of the total is Mesa's software OpenGL (`libLLVM` and
`libgallium`), loaded for an attempt Avalonia then gives up on. A machine with a GPU
loads its own driver instead.

## Where the time goes

A typical launch of v1.5.0, with the stopwatch running inside the app:

| Until | At | Step |
|---|---:|---:|
| `Main` | 30 ms | 30 |
| Avalonia's platform is set up (X11, OpenGL, fonts) | 111 ms | 79 |
| App styles loaded, view models built | 123 ms | 12 |
| `MainWindow` built | 152 ms | 29 |
| Window opened (templates, first layout) | 184 ms | 31 |
| First frame drawn | 221 ms | 37 |

The first window holds 532 elements, 178 of them inside something hidden. Styling
them takes about 17 ms, for the reason in
[`ui-thread-audit.md`](ui-thread-audit.md), round 2: every app style is tried on
every element.

## What was changed

- **Avalonia's trace log is in Debug builds only** (`Program.LogToTraceInDebug`).
  Without a GPU, Avalonia logs the OpenGL attempt it gave up on, with the
  exception. The text of that exception is the first stack trace of the process,
  and for it NativeAOT sorts the names of all methods in the app: 12 ms on the UI
  thread and 4 MB, for a log that a shipped build sends nowhere. With a working GPU
  there is no such entry, so the gain there is small or none.
- **Row details and the cell inspector join the window when they first open**
  (`ResultsGridPanel.ShowOverlay`). They were built with the panel, styled, moved to
  the window's root and styled again on every launch. This one does not depend on
  the GPU.

Same machine, 120 launches each, in random order:

| Build | First frame | Middle half | CPU | Memory |
|---|---:|---:|---:|---:|
| before | 187 ms | 183–189 | 201 ms | 184.8 MB |
| without the trace log | 188 ms | 173–196 | 209 ms | 186.9 MB |
| and overlays on first opening | 164 ms | 159–178 | 180 ms | 179.2 MB |

Three more runs of 40 to 50 launches gave 186 → 165, 190 → 165 and 189 → 166 ms. The
trace log alone shows no steady gain: it removes an early, cheap collection, and the
framebuffer's expensive one described above then hits more of the launches. In a
profile the overlays are 4 to 5 ms of the UI thread; the rest of the difference is
that the collection hits fewer launches again. About a quarter of the launches of
the final build still pay for it and take about 190 ms, as before.

## Left alone

- **Not trying OpenGL where there is no GPU** would save about 18 ms and 60 MB on
  such machines. It needs a guess about the hardware (`/dev/dri` also exists for
  virtual displays), and it would mostly make the benchmark look better.
- **Fewer app styles.** Grouping the styles of one control type under one parent
  style would cut the tries per element. Most of them are in `shared/nimbusUi`, so
  that is a change for both apps.
