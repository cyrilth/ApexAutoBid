/**
 * Client-side pacer for GatewayService's "strict" rate-limit policy (`backend/GatewayService/
 * Program.cs`'s `AddPolicy("strict", ...)`, `RateLimiting:Mutating` in `appsettings.json` --
 * `PermitLimit: 10`, `WindowSeconds: 60`, a FIXED window keyed per client IP). That policy
 * applies to every mutating auction/bid route: `POST`/`PUT`/`DELETE /api/auctions{/**catch-all}`
 * (create, update, delete, upload-url, thumbnail) and `POST /api/bids` (`appsettings.json`'s
 * `auctions-write*`/`bids-place` route entries) -- MUCH stricter than the 100/60s "general"
 * policy `./api.ts`'s read-only fixture calls share.
 *
 * Discovered empirically running Task 15 Batch C's full suite: with every spec's own throwaway
 * auction (create/edit/delete/bid, several per spec) all sharing this ONE client-IP budget, the
 * suite's total mutating-request count comfortably exceeds 10 well before a fixed 60s window
 * elapses -- and because it's a fixed (not sliding) window, once exhausted every further
 * mutating request 429s until the ENTIRE window resets, cascading into the specific test's own
 * 30s Playwright timeout (a `page.waitForURL` that never resolves) rather than a clean,
 * recoverable per-request retry.
 *
 * The fix is a small in-process token-bucket-style pacer: every helper that's about to trigger
 * a mutating Gateway request (`./auction-builder.ts`'s `createAuctionViaUi`, `./bidding.ts`'s
 * `submitBid`, `edit.spec.ts`'s "Save changes" click, `delete.spec.ts`'s "Yes, delete it" click)
 * awaits `throttleMutation()` immediately beforehand -- proactively sleeping, if needed, so this
 * process never issues more than `LIMIT` such requests in any rolling 60s span. Every mutating
 * call site in the suite is paced, including `create.spec.ts`'s and `register.spec.ts`'s inline
 * create-auction submits; `LIMIT` stays below the server's real `PermitLimit` (10) purely as a
 * safety margin (e.g. the dev server's own SSR-triggered requests sharing the client IP).
 *
 * PACING STATE IS FILE-BACKED, not in-memory. An in-process array was NOT enough even with
 * `workers: 1`: Playwright tears down and respawns the worker process after every failed test,
 * which wiped the array while the Gateway's fixed window (keyed per client IP, shared by every
 * spec, every worker, and even back-to-back runs) kept counting -- so a spec running right
 * after a failure saw an empty log and overran the budget (register.spec.ts's 429 on POST
 * /api/auctions). Reservations are therefore recorded in a timestamp log in `e2e/.auth/`
 * (gitignored) guarded by an exclusive-create lock file, making the budget shared across
 * processes, workers and consecutive runs. Guarantee: at most `LIMIT` reservations in any
 * rolling 60s span, which also bounds whichever fixed 60s window the server aligns. It is
 * deterministic: no retry-on-429, only waiting until a slot is provably free. Callers must
 * reserve one slot per mutating Gateway request the next UI action will fire.
 */
import fs from "node:fs";
import path from "node:path";
import { AUTH_DIR } from "./storage-state";

const WINDOW_MS = 60_000;
/**
 * Was 8 through Phase 8; lowered to 6 with Phase 11's admin specs, leaving a 4-request margin
 * for requests this process doesn't pace (e.g. the app server's own calls sharing the client IP).
 */
const LIMIT = 6;
/** Past the server's own window boundary, so a retry never races the exact reset instant. */
const RESET_BUFFER_MS = 500;

const LOG_PATH = path.join(AUTH_DIR, "mutation-throttle.json");
const LOCK_PATH = path.join(AUTH_DIR, "mutation-throttle.lock");
/** A lock older than this was left by a crashed process; critical sections last milliseconds. */
const STALE_LOCK_MS = 5_000;

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function withLock<T>(fn: () => T): Promise<T> {
  fs.mkdirSync(AUTH_DIR, { recursive: true });
  for (;;) {
    try {
      fs.closeSync(fs.openSync(LOCK_PATH, "wx"));
      break;
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error;
      try {
        if (Date.now() - fs.statSync(LOCK_PATH).mtimeMs > STALE_LOCK_MS) fs.rmSync(LOCK_PATH, { force: true });
      } catch {
        // Lock vanished between checks -- just retry.
      }
      await sleep(25);
    }
  }
  try {
    return fn();
  } finally {
    fs.rmSync(LOCK_PATH, { force: true });
  }
}

function readLog(now: number): number[] {
  try {
    const parsed: unknown = JSON.parse(fs.readFileSync(LOG_PATH, "utf8"));
    if (Array.isArray(parsed)) {
      return parsed.filter((t): t is number => typeof t === "number" && now - t < WINDOW_MS && t <= now);
    }
  } catch {
    // Missing/corrupt log -> empty budget history.
  }
  return [];
}

export async function throttleMutation(): Promise<void> {
  for (;;) {
    const waitMs = await withLock(() => {
      const now = Date.now();
      const recent = readLog(now);
      if (recent.length < LIMIT) {
        recent.push(now);
        // Atomic replace: write a temp file, then rename over the log. A crash mid-write
        // leaves the previous log intact instead of truncated JSON (which readLog would treat
        // as an empty history, reopening the post-failure 429 burst this file exists to stop).
        const tmpPath = `${LOG_PATH}.${process.pid}.tmp`;
        fs.writeFileSync(tmpPath, JSON.stringify(recent));
        fs.renameSync(tmpPath, LOG_PATH);
        return 0;
      }
      return WINDOW_MS - (now - recent[0]) + RESET_BUFFER_MS;
    });
    if (waitMs === 0) return;
    // Sleep OUTSIDE the lock so other callers aren't blocked, then re-check from scratch.
    await sleep(waitMs);
  }
}
