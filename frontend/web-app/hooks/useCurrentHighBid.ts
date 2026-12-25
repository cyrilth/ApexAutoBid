"use client";

import { useMemo } from "react";
import { useBidStore } from "@/components/BidStoreProvider";
import type { Bid, BidStatus } from "@/types/bid";

const ACCEPTED_STATUSES: ReadonlySet<BidStatus> = new Set(["Accepted", "AcceptedBelowReserve"]);

function acceptedAmounts(bids: Bid[]): number[] {
  return bids.filter((bid) => ACCEPTED_STATUSES.has(bid.bidStatus)).map((bid) => bid.amount);
}

/**
 * The auction's current high bid, kept live: starts from the server-rendered
 * value, then tracks every Accepted/AcceptedBelowReserve bid the page's
 * `BidStoreProvider` has seen since (this bidder's own via `prependBid`,
 * everyone else's via `useLiveBids`). Shared by `CurrentBidAmount` and
 * `BidPanel` so the headline price and the minimum-bid guidance can't
 * disagree.
 *
 * The server-rendered value stays in play as a floor because it can be higher
 * than any bid in the store (the bid fetch failed, or a seeded auction has a
 * price but no bids). The exception is when an admin has removed the bid it came
 * from: it is then stale, and the remaining bids decide.
 *
 * Display only -- the backend is the sole authority on what
 * actually counts (Requirements §3.3).
 */
export function useCurrentHighBid(initialHighBid: number | null): number | null {
  const bids = useBidStore((state) => state.bids);
  const removedBids = useBidStore((state) => state.removedBids);

  return useMemo(() => {
    const amounts = acceptedAmounts(bids);
    if (initialHighBid !== null && !acceptedAmounts(removedBids).includes(initialHighBid)) {
      amounts.push(initialHighBid);
    }
    return amounts.length === 0 ? null : Math.max(...amounts);
  }, [bids, removedBids, initialHighBid]);
}
