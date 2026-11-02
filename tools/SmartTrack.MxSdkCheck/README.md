# B1 offline MX Component SDK check

Stage B1 of `docs/architecture/SMART_TRACK_V2_PHASE_2_PLC_ADAPTER.md`, section 7. A separate console program: it
does not start the Smart Track client, does not read the client's configuration and does not need or enable any
real-write gate. It reuses the client's STA/COM binding (`StaComWorker`, `StaComObject`, `MxComponentComProbe`).

## What it does, and only this

1. Shows the process bitness (B1 is for the x86 deployment; a 64-bit process creates nothing).
2. Reads the COM registration of `ActUtlType.ActUtlType` / `ActUtlType64.ActUtlType64` (both registry views),
   the server file's version and SHA-256, installed MX Component / MELSOFT products, and the registered type library.
3. Loads the type library **without registering it** (`LoadTypeLibEx`, `REGKIND_NONE`) and compares the declared
   signatures of `ActLogicalStationNumber`, `Open`, `SetDevice` and `Close` with the binding's assumptions. Nothing is called.
4. Creates ActUtlType on a dedicated STA thread.
5. Sets `ActLogicalStationNumber = 1` and reads it back (this does not change the Communication Setup Utility).
6. Releases the object on the same STA thread and ends that thread.
7. Prints each step's result, time and exception (with HRESULT), and saves the log as `.txt` and `.json`.

**Never:** `Open`, `SetDevice`, `GetDevice`, `Close`; any Camera or PLC connection; changing the Utility's logical
stations; installing or registering anything; a real write. The program has no code path for these: the object
wrapper (`ComB1Target`) exposes only the station property and its release, and `MxSdkCheckBoundaryTests` checks the
built program's metadata and IL for any route to a device method, a registry write, a process start, a network
connection or a registering import.

**Not answered by B1** (stage B2, isolated endpoint): whether a message loop is needed, the behaviour of Open,
SetDevice and Close, and clean-up after a failed Open. A successful creation is not a pass of those.

## Build and run

```
dotnet publish tools/SmartTrack.MxSdkCheck -c Release -r win-x86 --self-contained true -p:PublishSingleFile=true -o <folder>
<folder>\SmartTrack.MxSdkCheck.exe [--out <results folder>] [--step-timeout-seconds <1-600>]
```

Self-contained: the target PC needs no .NET runtime. Results go to `.\mx-b1-check-results` unless `--out` is given.
A step that does not return within the timeout (default 30 s) stops the check: the state is reported as unknown and
nothing more is done.

| Exit code | Meaning |
|---|---|
| 0 | Steps executed without failure and declarations as assumed: still to be reviewed by the Owner and an independent reviewer |
| 1 | Executed with a failed step or a differing declaration |
| 2 | **Not executed** (no x86 registration, or a 64-bit process). Not a pass; no Fake substitutes for B1 |
| 3 | Incomplete: a step did not return in time |
| 64 | Unknown argument |
