import { test, expect } from "./fixtures/test";
import { createAuctionViaUi } from "./fixtures/auction-builder";
import { submitBid } from "./fixtures/bidding";
import { storageStatePath } from "./fixtures/storage-state";

/**
 * Admin bid removal (Requirements §10.2), against the LIVE stack: removing the highest bid must
 * lower the headline price and the minimum-bid guidance on the admin's own open page, without a
 * reload -- including when the price that page was first rendered with came from the removed bid.
 */
test.describe("admin bids", () => {
  test("removing the highest bid lowers the current and minimum bid without a reload", async ({ browser }) => {
    const bobContext = await browser.newContext({ storageState: storageStatePath("bob") });
    const auctionId = await createAuctionViaUi(await bobContext.newPage(), {
      make: `E2E Admin Bids ${Date.now()}`,
      model: "RemoveBid",
      color: "Silver",
      year: 2024,
      mileage: 25,
      reservePrice: 0,
    });
    await bobContext.close();

    const tomContext = await browser.newContext({ storageState: storageStatePath("tom") });
    const tomPage = await tomContext.newPage();
    await tomPage.goto(`/auctions/${auctionId}`);
    for (const amount of [500, 700]) {
      await submitBid(tomPage, amount);
      await expect(tomPage.getByRole("status").filter({ hasText: `high bidder at $${amount}` })).toBeVisible();
    }
    await tomContext.close();

    const adminContext = await browser.newContext({ storageState: storageStatePath("admin") });
    const adminPage = await adminContext.newPage();
    const currentBid = adminPage.getByText("Current bid", { exact: true }).locator("xpath=following-sibling::p");

    // The auction's stored price follows a bid asynchronously. Reload until the server-rendered
    // HTML itself carries $700, so the page really does start from the bid about to be removed.
    await expect(async () => {
      const auction = await adminPage.goto(`/auctions/${auctionId}`);
      expect(await auction!.text()).toContain('\\"initialHighBid\\":700');
    }).toPass({ timeout: 15_000 });
    await expect(currentBid).toHaveText("$700");

    async function removeBid(amount: number) {
      const row = adminPage.locator("ul li").filter({ hasText: `$${amount}` });
      await row.getByRole("button", { name: "Remove bid by tom" }).click();
      await expect(row).toHaveCount(0);
    }

    await removeBid(700);
    await expect(currentBid).toHaveText("$500");
    await expect(adminPage.getByText("Minimum bid: $501")).toBeVisible();

    await removeBid(500);
    await expect(currentBid).toHaveText("No bids yet");
    await expect(adminPage.getByText("Minimum bid: $1", { exact: true })).toBeVisible();

    await adminContext.close();
  });
});
