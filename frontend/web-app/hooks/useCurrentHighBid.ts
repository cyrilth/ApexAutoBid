"use client";

import { useMemo } from "react";
import { useBidStore } from "@/components/BidStoreProvider";
import type { BidStatus } from "@/types/bid";

const ACCEPTED_STATUSES: ReadonlySet<BidStatus> = new Set(["Accepted", "AcceptedBelowReserve"]);

/**
 * The auction's current high bid, kept live: starts from the server-rendered
 * value, then tracks every Accepted/AcceptedBelowReserve bid the page's
 * `BidStoreProvider` has seen since (this bidder's own via `prependBid`,
 * everyone else's via `useLiveBids`). Shared by `CurrentBidAmount` and
 * `BidPanel` so the headline price and the minimum-bid guidance can't
 * disagree. Display only -- the backend is the sole authority on what
 * actually counts (Requirements §3.3).
 */
export function useCurrentHighBid(initialHighBid: number | null): number | null {
  const bids = useBidStore((state) => state.bids);

  return useMemo(() => {
    const accepted = bids.filter((bid) => ACCEPTED_STATUSES.has(bid.bidStatus)).map((bid) => bid.amount);
    return accepted.length === 0 ? initialHighBid : Math.max(initialHighBid ?? 0, ...accepted);
  }, [bids, initialHighBid]);
}
