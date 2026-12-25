"use client";

import { useCurrentHighBid } from "@/hooks/useCurrentHighBid";
import { formatCurrency } from "@/lib/format";

interface CurrentBidAmountProps {
  /** `auction.currentHighBid` at the time of the page's server render. */
  initialHighBid: number | null;
}

/**
 * The headline "Current bid" figure on the auction detail page. Client
 * Component so it updates as bids arrive, without a page reload. Must render
 * inside a `BidStoreProvider`.
 */
export function CurrentBidAmount({ initialHighBid }: CurrentBidAmountProps) {
  const highBid = useCurrentHighBid(initialHighBid);

  return <>{highBid != null ? formatCurrency(highBid) : "No bids yet"}</>;
}
