import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { auth } from "@/auth";
import { AuctionCountdown } from "@/components/AuctionCountdown";
import { AuctionGallery } from "@/components/AuctionGallery";
import { AuctionLiveStatusWatcher } from "@/components/AuctionLiveStatusWatcher";
import { AuctionStatusBadge } from "@/components/AuctionStatusBadge";
import { BidHistory } from "@/components/BidHistory";
import { BidPanel } from "@/components/BidPanel";
import { BidStoreProvider } from "@/components/BidStoreProvider";
import { CurrentBidAmount } from "@/components/CurrentBidAmount";
import { DeleteAuctionButton } from "@/components/DeleteAuctionButton";
import { DetailedSpecs } from "@/components/DetailedSpecs";
import { LiveBanners } from "@/components/LiveBanners";
import { PostSaleContact } from "@/components/PostSaleContact";
import { ShareButtons } from "@/components/ShareButtons";
import { getActiveBanners } from "@/lib/admin-banners-service";
import { summarizeAuction } from "@/lib/auction-copy";
import { getAuctionById } from "@/lib/auction-service";
import { getBidsForAuction } from "@/lib/bid-service";
import { formatCurrency } from "@/lib/format";
import { hasAdminRole } from "@/lib/roles";
import { getSiteUrl } from "@/lib/site-url";
import type { Bid } from "@/types/bid";

const AUCTION_BANNER_SCOPES = ["Global", "Auction"] as const;

interface AuctionDetailPageProps {
  params: Promise<{ id: string }>;
}

// ── generateMetadata (Task 5.6) ──────────────────────────────────────────
//
// Reuses lib/auction-service.ts's `getAuctionById` -- same URL/options as the
// page component below calls it with, so Next's automatic fetch memoization
// (Docs: "fetch requests are automatically memoized ... across
// generateMetadata ... Layouts, Pages") collapses the two into a single
// network request per page load rather than fetching the auction twice.

export async function generateMetadata({ params }: AuctionDetailPageProps): Promise<Metadata> {
  const { id } = await params;
  const auction = await getAuctionById(id);

  if (!auction) {
    return { title: "Auction not found" };
  }

  const title = `${auction.year} ${auction.make} ${auction.model}`;
  const description = summarizeAuction(auction);
  // Primary image is images[0] (SortOrder = 0, backend pre-sorted) -- its
  // thumbnail is preferred, falling back to the full-size image (Requirements §4).
  const primaryImage = auction.images[0];
  const imageUrl = primaryImage?.thumbnailUrl ?? primaryImage?.url;
  const canonicalUrl = `${getSiteUrl()}/auctions/${auction.id}`;

  return {
    title,
    description,
    openGraph: {
      title,
      description,
      url: canonicalUrl,
      images: imageUrl ? [{ url: imageUrl }] : undefined,
    },
    twitter: {
      card: "summary_large_image",
      title,
      description,
      images: imageUrl ? [imageUrl] : undefined,
    },
  };
}

export default async function AuctionDetailPage({ params }: AuctionDetailPageProps) {
  const { id } = await params;
  const auction = await getAuctionById(id);

  if (!auction) {
    notFound();
  }

  // Bid history is a secondary panel on this page -- if the Bidding Service
  // is unreachable, degrade to an inline message rather than failing the
  // whole page (mirrors AuctionResults's identical try/catch for the search
  // fetch on the listing page).
  let bids: Bid[] = [];
  let bidsFailed = false;
  try {
    bids = await getBidsForAuction(id);
  } catch {
    bidsFailed = true;
  }

  const isSold = auction.status === "Finished";
  const isLive = auction.status === "Live";
  const bidLabel = isSold ? "Sold for" : "Current bid";

  // Edit link (Task 6) / Delete button (Task 7) -- shown only to the
  // auction's own seller or an admin; the PUT/DELETE api/auctions/{id}
  // endpoints enforce the real ownership check regardless, this just avoids
  // dangling the controls in front of everyone else.
  const session = await auth();
  const isSignedIn = Boolean(session?.user?.username);
  // Deliberately narrower than `canEdit` below (no admin bypass) -- the
  // backend's own rule (BidAppService.PlaceBidAsync) is a literal
  // `auction.Seller == bidder` comparison; an admin who isn't the seller
  // can still bid (Requirements §3.3).
  const isSeller = isSignedIn && session!.user.username === auction.seller;
  const canEdit = isSignedIn && (isSeller || hasAdminRole(session!.user.role));

  const title = `${auction.year} ${auction.make} ${auction.model}`;
  const shareUrl = `${getSiteUrl()}/auctions/${auction.id}`;
  const shareText = summarizeAuction(auction);

  // Anonymous, and never load-bearing to the page itself (Task 8.6) -- degrades to no banner
  // rather than failing the whole page if the Auction Service is briefly unreachable.
  //
  // Deliberately fetched with NO `scope`/`auctionId` filter: the backend's `auctionId` filter
  // (`BannerRepository.GetActiveAsync`) matches it against EVERY banner regardless of scope,
  // which would incorrectly exclude Global banners (whose `AuctionId` is always null) from
  // this page. Fetching every currently-active banner and filtering client-side
  // (`LiveBanners`'s `scopes`/`auctionId` props) is what actually reproduces "Global + this
  // auction's own Auction-scoped banners".
  let banners: Awaited<ReturnType<typeof getActiveBanners>> = [];
  try {
    banners = await getActiveBanners();
  } catch {
    banners = [];
  }

  return (
    <div className="mx-auto w-full max-w-7xl space-y-6 px-4 py-8 sm:px-6">
      <LiveBanners initialBanners={banners} scopes={AUCTION_BANNER_SCOPES} auctionId={auction.id} />
      <AuctionLiveStatusWatcher auctionId={auction.id} />

      <Link
        href="/"
        className="text-sm font-medium text-primary-700 hover:underline focus:outline-none focus:ring-2 focus:ring-primary-400"
      >
        &larr; Back to auctions
      </Link>

      {/* Two columns on lg (image + specs left, bid panel + history right), stacked on mobile (Docs/DesignGuide.md §4). */}
      <div className="grid grid-cols-1 gap-8 lg:grid-cols-2">
        <div className="space-y-6">
          <AuctionGallery images={auction.images} alt={title} />
          <DetailedSpecs auction={auction} />
          <ShareButtons url={shareUrl} title={title} text={shareText} />
        </div>

        {/* BidStoreProvider (Task 9) wraps both the bid panel and the bid
            history so a placed bid appears at the top of the history
            instantly, without a page reload -- see its own remarks for why
            this is a per-render Context provider rather than a module-level
            store. */}
        <BidStoreProvider initialBids={bids}>
          <div className="space-y-6">
            <div className="space-y-4 rounded-lg border border-slate-200 bg-white p-4">
              <div className="flex items-start justify-between gap-2">
                <h1 className="text-2xl font-bold text-slate-900">{title}</h1>
                <div className="flex items-center gap-2">
                  <AuctionStatusBadge item={auction} />
                  {/* Styled Link, not Flowbite `Button as={Link}` -- Button is a
                      Client Component and can't receive a function component
                      as a prop from this Server Component (RSC serialization). */}
                  {canEdit && (
                    <Link
                      href={`/auctions/${auction.id}/edit`}
                      className="rounded-lg border border-slate-300 bg-white px-2 py-1 text-xs font-medium text-slate-700 hover:bg-slate-100 focus:outline-none focus:ring-4 focus:ring-primary-400"
                    >
                      Edit
                    </Link>
                  )}
                  {/* DeleteAuctionButton is a small Client Component (needs the
                      Flowbite Modal + confirm/cancel interactivity) -- everything
                      else on this page stays a Server Component. */}
                  {canEdit && <DeleteAuctionButton auctionId={auction.id} displayName={title} />}
                </div>
              </div>

              <div>
                <p className="text-sm text-slate-500">{bidLabel}</p>
                <p className="text-3xl font-bold text-slate-900">
                  {isSold && auction.soldAmount != null ? (
                    formatCurrency(auction.soldAmount)
                  ) : (
                    <CurrentBidAmount initialHighBid={auction.currentHighBid ?? null} />
                  )}
                </p>
              </div>

              {/* Countdown prominent near the bid panel (Docs/DesignGuide.md §7) --
                  both live inside this same card, countdown directly above. */}
              <AuctionCountdown auctionEnd={auction.auctionEnd} isLive={isLive} />

              <div className="border-t border-slate-200 pt-4">
                <BidPanel
                  auctionId={auction.id}
                  isLive={isLive}
                  initialHighBid={auction.currentHighBid ?? null}
                  isSignedIn={isSignedIn}
                  isSeller={isSeller}
                  isEmailVerified={session?.user?.isEmailVerified ?? false}
                />
              </div>
            </div>

            <PostSaleContact auction={auction} />

            <div>
              <h2 className="mb-3 text-xl font-semibold text-slate-900">Bid history</h2>
              {bidsFailed ? (
                <div className="rounded-lg border border-red-200 bg-red-50 px-4 py-6 text-center">
                  <p className="text-sm font-medium text-red-700">
                    We couldn&apos;t load the bid history right now. Please try again shortly.
                  </p>
                </div>
              ) : (
                <BidHistory auctionId={auction.id} canRemoveBids={isSignedIn && hasAdminRole(session!.user.role)} />
              )}
            </div>
          </div>
        </BidStoreProvider>
      </div>
    </div>
  );
}
