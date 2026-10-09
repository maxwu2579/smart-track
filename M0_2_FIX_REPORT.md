# Smart Track V2 — M0.2 Fix Report

Client Logging Reliability Fix  
Date: 2026-10-08 (Asia/Shanghai)  
Responds to: the independent review of M0.1 (delivered in chat; findings P1-A, P1-B, P2-A)  
Project: `C:\Dev\SmartTrackV2`

## 1. Executive Summary

All three findings are fixed inside the existing logging module. No logging framework or package was added, and the module was not redesigned.

| Finding | Status | Summary |
|---|---|---|
| P1-A Shutdown timeout does not stop the writer | Fixed | After a timeout the writer starts no further write. Queued entries are dropped exactly once. A write already in progress is reported as *uncertain* until it returns. |
| P1-B Retention failures are silent | Fixed | Deletion failures set an observable retention-failing state, are retried with every write, and are bounded by a hard file limit. |
| P2-A One entry can exceed the file limit | Fixed | An entry is shortened, by UTF-8 byte length and only between characters, to fit the file limit. No file exceeds `MaxFileSizeBytes`. |

Results: **build 0 warnings / 0 errors, xUnit 85 passed (was 59), pytest 60 passed (unchanged).** The .NET suite was run 20 times in a row without a failure.

No backend file and no configuration file changed. Nothing was staged, committed or pushed. M1 was not started.

## 2. P1-A Root Cause

In M0.1, `Dispose` did this on a timeout:

```csharp
if (!_writer.Wait(timeout))
{
    _status.RecordDropped(_queue.Reader.Count);
}
```

Two things were wrong, as the review said:

1. **Nothing told the writer to stop.** The queue was completed, not cancelled, so once a blocked disk recovered the writer drained every remaining entry to the file, after `Dispose` had returned.
2. **The count was therefore false.** Entries reported as dropped were later written. Entries the writer had already taken from the queue were not counted at all, whatever happened to them.

The M0.1 test for this case asserted one dropped entry and then released the disk without checking the file, so it did not notice that both entries were written afterwards.

## 3. Shutdown Design and Semantics

The writer and `Dispose` now hand over through one small lock. The lock guards three fields and is never held across file I/O, so it cannot block either side on the disk.

**Writer, per entry**

1. *Claim*, under the lock: if the log has been abandoned, stop; otherwise mark this entry as in flight.
2. *Write*, outside the lock: open or roll the file if needed, then one unbuffered operating-system write.
3. *Resolve*, under the lock: clear the in-flight mark and record the outcome.

The writer also takes entries from the queue only under the lock.

**`Dispose`**

1. **Refuse new entries.** The queue is completed; from then on every log call is counted as rejected and returns immediately.
2. **Bounded wait.** Wait up to `ShutdownFlushMilliseconds` for the writer to drain. If it finishes, shutdown was clean and every accepted entry is written or lost to a write failure.
3. **Abandon**, under the lock, if the wait timed out:
   - set the abandoned flag;
   - count as dropped every entry still in the queue plus every entry the writer took but has not claimed;
   - if an entry is in flight, count it as uncertain.

Because claiming and abandoning use the same lock, the two cannot interleave. An entry is either claimed before abandonment, and is then the single in-flight entry, or it is never claimed, and is then never written.

**What is and is not promised**

| Situation at the timeout | Outcome |
|---|---|
| Entry still in the queue | Dropped. Never written. |
| Entry taken by the writer but not yet claimed | Dropped. Never written. |
| Writer blocked opening a file for its entry | Uncertain at first. When the open returns, the writer sees the abandoned flag and does not start the write: the entry becomes dropped. |
| Writer blocked inside the operating-system write | Uncertain. The call cannot be cancelled. When it returns, the entry becomes written or lost to a write failure. |
| The blocked call never returns | The entry stays uncertain, and the writer task stays blocked until the process exits. |

No thread is terminated and no handle is closed from another thread. `Dispose` is bounded for the caller in every case; a second `Dispose` returns at once. With `ShutdownFlushMilliseconds` set to 0, `Dispose` does not wait at all and goes straight to abandonment.

After abandonment the writer does two more things: it closes the file it has open, and it exits. It performs no retention deletes and opens no further file.

## 4. Queue and Counter Behaviour

Counters on `FileLogStatus`:

| Counter | Meaning |
|---|---|
| `AcceptedEntries` | placed on the queue |
| `WrittenEntries` | the operating-system write returned successfully |
| `EntriesLostToWriteFailures` | accepted, but the write (or the open before it) failed |
| `DroppedAtShutdown` | accepted, definitely not written because shutdown timed out |
| `UncertainEntries` | write in progress when shutdown timed out and not yet returned; at most 1 |
| `DroppedQueueFull` | refused because the queue was full; never accepted |
| `RejectedAfterShutdown` | refused because shutdown had begun; never accepted |
| `TruncatedEntries` | shortened to fit; these are also accepted and written |
| `DroppedEntries` | `DroppedQueueFull + RejectedAfterShutdown + DroppedAtShutdown` |

Invariant, asserted by the tests after every shutdown scenario:

```text
AcceptedEntries = WrittenEntries + EntriesLostToWriteFailures + DroppedAtShutdown + UncertainEntries
attempts        = AcceptedEntries + DroppedQueueFull + RejectedAfterShutdown
```

How the review's requirements are met:

- **No double counting.** Each entry is resolved in exactly one place. When a write fails, the failed entry is recorded when it resolves and the rest of its batch is recorded from the unclaimed count, which shutdown zeroes if it has already counted them.
- **Never "dropped" if it may still be written.** Only entries that were never claimed are dropped. The one claimed entry is uncertain until its call returns.
- **Uncertain is transient.** It moves to written, lost or dropped, and the uncertain count is decremented in the same step.
- **Still non-blocking.** A log call formats a line and calls `TryWrite`. It takes no lock.

Each counter is exact. Reading several of them is not an atomic snapshot while the writer is running.

`FileStream` buffering is now off (`bufferSize: 1`), so "written" means the operating system accepted that entry, not that it sits in a user-mode buffer waiting for a later flush. This is what makes one entry equal one write.

## 5. P1-B Retention Failure Fix

**Before:** `DeleteFilesBeyondRetention` caught `IOException` and `UnauthorizedAccessException` and did nothing. Status stayed "OK" while files accumulated.

**Now:**

- Each file is deleted individually. A failure on one does not stop the others.
- Any failure calls `RecordRetentionFailed(exceptionType, filesOverLimit)`. A fully successful pass calls `RecordRetentionSucceeded()`.
- Failures are reported through `FileLogStatus` and once through `System.Diagnostics.Trace`. Nothing is logged through the provider itself.
- While retention is failing it is retried at the start of every write, so a transient lock clears on the next entry rather than at the next roll.

**Health states** (`FileLogStatus.Health`, most serious wins):

| State | Meaning | "Local log" line |
|---|---|---|
| `Healthy` | writing, retention fine | `OK`, or `OK (N entries were lost earlier)` |
| `RetentionFailing` | writing, old files cannot be deleted | `Writing, but old log files cannot be deleted (IOException); 1 over the limit` |
| `WriteFailing` | the latest write failed | `Not writing to the log file (IOException); N entries lost`, plus the retention text if both apply |
| `ShutdownTimedOut` | shutdown gave up on the writer | `Stopped: shutdown timed out; N entries lost, M uncertain` |

The existing indicator in `MainForm` now treats anything other than `Healthy` as unhealthy. That is the only change outside the logging folder: one condition.

**Ownership.** A file is managed only if its name matches `client-YYYYMMDD-NNNN.log` exactly. Previously the pattern was the wildcard `client-*.log`. Files are ordered by date and numeric sequence. Nothing else in the folder is listed for deletion.

**Repeated failure and the storage limit.** Retention now runs before a new file is created rather than after.

- Normal case: at most `RetainedFileCount` files.
- Old files cannot be deleted: logging continues and the state is `RetentionFailing`.
- Undeletable files reach `2 × RetainedFileCount`: no new file is created. Entries are lost and counted, the state is `WriteFailing` with the type `LogStorageLimit`, and the retention failure stays visible alongside it. Logging resumes by itself when deletion succeeds.

What can be claimed: files owned by this logger never exceed `2 × RetainedFileCount × MaxFileSizeBytes`. What cannot: this is not a limit on the folder or the disk. Other files there are not counted, and a disk that is already full fails as an ordinary write failure.

## 6. P2-A Oversized Entry Fix

Policy chosen: **truncate safely.**

- One entry, line break included, is at most `min(8 KiB, MaxFileSizeBytes)` bytes of UTF-8. The 8 KiB constant is `FileLoggerOptions.MaxEntryBytes`. The previous limit was 4,000 characters, which is up to 12,000 bytes and ignored the file limit.
- The length is measured in encoded bytes. The cut is made between Unicode scalar values, so a multi-byte sequence or a surrogate pair is never split.
- The message is shortened first, so the timestamp, level, component and exception type survive. Only if those alone do not fit (an absurdly long component name) is the whole line shortened.
- A shortened entry ends with `...[truncated]` and is counted in `TruncatedEntries`.
- An entry is never split across files. Since every entry fits an empty file and a file rolls before it would overflow, no file exceeds `MaxFileSizeBytes`.

The minimum `MaxFileSizeBytes` stays at 1024.

## 7. Files Modified

**Added (2)**

- `tests/SmartTrack.ClientCore.Tests/FileLoggerReliabilityTests.cs`
- `M0_2_FIX_REPORT.md`

**Modified (6)**

- `client/SmartTrack.ClientCore/Logging/FileLoggerProvider.cs` — shutdown protocol, per-entry accounting, retention, truncation
- `client/SmartTrack.ClientCore/Logging/FileLogStatus.cs` — counters, `FileLogHealth`, retention and shutdown states
- `client/SmartTrack.ClientCore/Logging/FileLoggerOptions.cs` — `MaxEntryBytes`, `HardFileLimit`, documentation
- `client/SmartTrack.Client/MainForm.cs` — one condition, so the indicator shows every unhealthy state
- `tests/SmartTrack.ClientCore.Tests/FileLoggerProviderTests.cs` — one test's expectations corrected (below); one helper now reuses the provider's open call
- `README.md` — logging behaviour, option descriptions, link to this report

Verified by hash against a baseline taken before the first edit: the other 47 files are unchanged, including every backend file, `appsettings*.json`, `.env.example`, `.gitignore`, all project files and the solution.

**The one changed existing test.** `Dispose_gives_up_after_the_configured_wait_when_the_disk_is_stalled` asserted `DroppedEntries == 1` at the timeout. That number encoded the defect: the in-flight entry was not counted and the "dropped" one was later written. The test now asserts one uncertain and one dropped at the timeout, and, after the disk is released, zero written, two dropped and an empty log. No assertion was removed without a stricter replacement, and no other existing test was altered.

## 8. Tests Added

26 new test cases in `FileLoggerReliabilityTests.cs`. Blocked disks are staged with events on the file-open seam and on a wrapping stream, not with sleeps.

| Required | Test |
|---|---|
| A. Timeout while the writer is blocked | `Timeout_during_a_blocked_write_drops_the_queue_and_leaves_one_entry_uncertain` |
| B. Queued entries after the timeout | same test: 3 queued entries dropped, never written |
| C. Release of the blocked writer after the timeout | same test: the entry resolves to written, exactly one line on disk; `Uncertain_entry_becomes_lost_when_the_blocked_write_finally_fails`; the open-blocked case in the corrected existing test |
| D. Written / dropped / in-flight accounting | the balance invariant is asserted in every shutdown test, at the timeout and after release |
| E. No queued write starts after shutdown | `No_write_starts_once_shutdown_has_timed_out`: 20 accepted, 1 write call, 19 dropped |
| F. Concurrent logging during shutdown | `Logging_from_several_threads_while_shutting_down_never_throws_and_always_balances` |
| G. Repeated `Dispose` | in the timeout test (counters unchanged, returns at once) and `Clean_shutdown_writes_everything_and_repeated_dispose_is_harmless` |
| H. Retention deletion failure | `Retention_failure_is_reported_while_logging_continues_and_clears_on_recovery`, using a real handle that denies deletion |
| I. Observable unhealthy status | same test, and `Logging_stops_at_the_hard_file_limit_and_resumes_when_files_can_be_deleted` |
| J. Recovery after a transient retention failure | both tests above: health returns to `Healthy` and the old files are gone |
| K. A single oversized entry | `Entry_one_byte_too_long_is_truncated_with_a_marker`, `Truncation_keeps_the_exception_type`, `Oversized_component_name_cannot_push_an_entry_past_the_limit`, `With_default_limits_an_entry_is_capped_at_the_entry_size`, `Oversized_entries_roll_like_any_other_and_no_file_exceeds_the_limit` |
| L. UTF-8 multi-byte boundary | `Entry_that_exactly_fills_the_file_is_written_whole`, `Multibyte_entry_that_exactly_fills_the_file_is_written_whole`, `Multibyte_entry_over_the_limit_is_cut_between_characters` (2-, 3- and 4-byte characters, decoded strictly), `TruncateUtf8_never_exceeds_the_byte_limit_or_splits_a_character` (7 cases) |
| M. Existing rolling behaviour | unchanged and passing: `File_rolls_before_exceeding_the_size_limit`, `Old_files_are_deleted_so_disk_use_stays_bounded`, `Each_day_gets_its_own_file_and_a_restart_continues_the_latest_one` |
| N. Existing concurrent logging | unchanged and passing: `Concurrent_writers_lose_nothing_and_never_interleave_lines` |

Also added: `Zero_flush_time_abandons_immediately_and_still_accounts_for_every_entry` and `Retention_only_touches_files_this_logger_owns` (six look-alike file names survive).

All tests write only to a fresh folder under the user's temp directory and delete it afterwards. No test touches `%LOCALAPPDATA%\SmartTrackV2\logs`.

## 9. Build and Test Results

Run in `C:\Dev\SmartTrackV2`.

| Check | Result |
|---|---|
| `dotnet build SmartTrackV2.sln` | Succeeded, 0 warnings, 0 errors |
| `dotnet test SmartTrackV2.sln` | 85 passed, 0 failed, 0 skipped |
| Repeatability | 20 consecutive runs, 20 passed |
| `python -m pytest` | 60 passed; 1 Starlette deprecation warning, as before |
| WinForms client | started, window "Smart Track V2" visible, closed normally with exit code 0; start, health-check and "Client stopped" lines were flushed to the log |
| Backend and configuration files | unchanged by hash |

No test failed at any point in this round. The backend Health API was not re-run over HTTP because no backend file changed; pytest covers it.

One side effect to be aware of: starting the client for the smoke test appended its three normal lines to the application's own log in `%LOCALAPPDATA%\SmartTrackV2\logs`. That is the application running, not a test. I also deleted six leftover test folders under `%TEMP%\SmartTrackV2.Tests` from failed runs during M0.1; a fresh run now leaves none.

## 10. Remaining Limitations

- **A blocked operating-system call is not cancelled.** If it never returns, the writer task and one thread-pool thread stay blocked until the process exits, and one entry stays uncertain.
- **"Written" is not "on disk".** It means the operating system accepted the data. There is no flush-to-disk per entry.
- **An empty file can be left behind** if a file open was in progress when shutdown timed out.
- **The shutdown-timeout state cannot be seen in the window**, because the window is already closed. It is reported through `Trace` and `FileLogStatus` only.
- **Counters are not an atomic snapshot** while the writer is running.
- **The storage bound covers owned files only**, as described in section 5.
- **Truncation loses content.** It is marked and counted, not recoverable.
- **Retention retry lists the log folder on every write while it is failing.** The folder is small; this is a deliberate trade for prompt recovery.
- **One M0-format file is no longer managed.** `client-20261008.log` (643 bytes) in the real log folder does not match the ownership pattern and will stay until removed by hand.
- **Three tests poll a counter** (the two retention-failure tests and the concurrent-shutdown test) with a 10-second ceiling, because there is no event for "the background writer has processed this entry". They do not sleep.
- **Not verified interactively:** the non-OK texts of the "Local log" line were checked through `FileLogStatus` in tests, not by looking at the window.

Open findings: **no P0, no P1.** P2-01 from the M0 review (httpx deprecation warning, no full dependency lock) remains open and was explicitly out of scope.

## 11. Git Status

```text
## No commits yet on main
commits: 0    staged: 0    untracked: 55    remotes: none
```

No `git add`, commit, push, remote or second repository. `.gitignore` was not changed. The OneDrive rollback copy was not touched and still has no `.git`.

## 12. Ready for Independent Review?

**Yes.** M0.2 is ready for independent review. The points most worth checking are the claim/abandon hand-over in `FileLoggerProvider.TryWriteLine` and `Dispose`, and the corrected expectation in the one pre-existing test.

M1 has not been started. The baseline commit is still to be made after this review.
