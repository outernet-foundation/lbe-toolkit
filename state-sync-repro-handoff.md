# State-sync registration loss: the bugs and the fix

Transient review handoff; the tests are the durable artifact. Run them from the repo root:

```
uv run test-unity --project LbeToolkit --test-platform EditMode
```

## The bugs

`ADD_ID` registrations are sent exactly once, to `Others`, and never reconciled — while the high-frequency sync messages that depend on them repeat forever. Lose one registration and that primitive is orphaned on the receiver for the rest of the session: every sync frame logs `Target state not found` and drops the value. A four-headset session on 2026-12-16 logged 8,760 of these in three hours. Each loss path below is a test.

- **Repro1** — a primitive added while the client is disconnected: the local registration survives, `SendEvent` throws before the announcement is sent, and the dedupe path never re-announces.
- **Repro2** — a reconnect mints a new participant id: receivers drop the old id's registrations on player-left and no new announcements arrive (scene managers are not recreated on reconnect), so the reconnected sender's syncs all miss.
- **Repro3** — a manager awaiting initial sync that becomes host never gets `synchronized = true` (the constructor's host path does) and silently ignores all incoming syncs.

## The fix

- Receivers upsert `ADD_ID` registrations idempotently; the old subscription is disposed before insertion (the `onDispose` cascade requires that order).
- Senders re-announce their local primitives on every (re)join and host change.
- An add made while disconnected defers its announcement to rejoin instead of throwing.
- Host promotion sets `synchronized = true`, matching the constructor.
- Sends while disconnected are skipped; dirty state persists and flushes on reconnect.
- `Dispose`, `RemoveHighFrequencyPrimitiveInternal`, and `HandlePlayerLeft` null-guard `subscription` (unresolved targets leave it null; this NREd in production during reconnects).

Accepted gap: a `REMOVE_ID` issued while disconnected is dropped; receivers clean up via `HandlePlayerLeft`.

## Test-harness gotchas

`Subscribe` delivers the current value immediately, so primitives are dirty from add time. `Time.time` is frozen per synchronous edit-mode test, so each primitive sends at most once — the repros perturb before any sync call for that reason.
