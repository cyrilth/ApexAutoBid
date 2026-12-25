"use client";

import { useSyncExternalStore } from "react";

const subscribeNoop = () => () => {};

/**
 * A date and time in the visitor's own locale and time zone. The server knows
 * neither (it runs in UTC), so text it rendered would differ from the
 * browser's and fail hydration (React error #418). It emits a placeholder
 * instead, and the real value appears right after hydration -- the same
 * approach as `AuctionCountdown`.
 */
export function LocalDateTime({ value }: { value: Date | string }) {
  const mounted = useSyncExternalStore(
    subscribeNoop,
    () => true,
    () => false,
  );

  return <>{mounted ? new Date(value).toLocaleString() : "…"}</>;
}
