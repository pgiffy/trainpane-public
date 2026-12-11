# Business

TrainPane LLC: the company, its bank account, what TrainPane costs and who pays it, and how payments and tax work. The to-do list is in [roadmap.md](roadmap.md); the product side of payments is in [platform.md](platform.md#free-trial-and-payments).

This is bookkeeping, not tax or legal advice. Check the startup-cost, contribution and sales tax treatment with a tax preparer.

## TrainPane LLC

**Formed 2026-10-28**: a member-managed, single-member Montana LLC, with Northwest Registered Agent as its registered agent (decided 2026-10-13). Its Privacy by Default puts Northwest's Whitefish, Montana address on every address on the filing (registered agent, principal office, mailing, organizer), so no home address enters the public record. Changing an address later doesn't remove it from the filing history or from the data brokers that copy filings, so it was set up this way from the start.

| Item | Status |
| --- | --- |
| Articles of Organization | Filed and approved 2026-10-28 |
| EIN | Issued 2026-11-02 (CP 575 saved). The responsible party is the owner, which stays private; the mailing address is Northwest's |
| Bank | Mercury business checking, opened 2026-11-02 ([below](#bank)) |
| D-U-N-S number | Requested 2026-11-02 through Apple's D-U-N-S lookup form, with the legal name and address exactly as on the Articles. D&B's iResearch team asked for documents on 2026-11-03 (case #11228780); the Formation document, the CP 575 and their Business Information Form were sent by 2026-11-07. Then a few business days for the number, and up to 2 more before Apple sees it. Answer any verification call |
| Business phone | (406) 602-5443, a free Google Voice number on the owner's personal Google account (Workspace accounts need the paid Voice license), forwarding to the owner's cell. Use it for D&B, Apple and Stripe, so the personal number stays off business records |
| Operating agreement | Signed (noted 2026-11-06), from Northwest's template in its client portal. Not filed with the state; banks and Apple may ask for it, D&B doesn't |
| Annual report | Due each April 15; free through 2027, then $20 ($15 extra if late). Northwest sends reminders |

Montana has no general state business license and no sales tax. The registered agent and principal office need physical street addresses (no PO box); the mailing address may be a PO box.

## Bank

**Mercury** business checking (decided 2026-11-02): $0/month, no minimum balance, free ACH and domestic wires. Mercury is a fintech, not a bank; the accounts are held at its partner banks (Choice Financial Group and Column N.A.), with FDIC insurance up to $5M through their sweep network. Non-USD card purchases cost 3%, non-USD wires 1%. Terms checked on mercury.com on 2026-11-02.

- Every TrainPane cost goes on the Mercury card or account, and nothing personal does. Keeping the two apart is what makes the LLC's liability protection hold.
- A second Mercury account, "Taxes", for setting aside part of each payout once there's income.
- Stripe pays out to the checking account ([Payments](#payments)).

## Running costs

| Item | Cost | Per year | Notes |
| --- | --- | --- | --- |
| Strava subscription | $11.99/month | $143.88 | On `admin@trainpane.com`; required for any API access since June 2026. $79.99 if paid yearly |
| trainpane.com domain (Bluehost) | $25/year | $25.00 | Bought 2026-10-06 |
| Google Workspace | $7/month | $84.00 | `admin@`, `support@` and `feedback@trainpane.com` |
| Render Starter web service | $7/month | $84.00 | `trainpane-api`, the backend and upload worker |
| MongoDB Atlas M0 | $0 | $0.00 | Free tier, 512 MB |
| Northwest Registered Agent | $125/year | $125.00 | From year two; the first year came with formation |
| Montana annual report | $0 | $0.00 | Waived through 2027, then $20/year |
| **Total** | | **$461.88** | From year two; $336.88 in the first year |

Also free: Authgear, the Render static site (`trainpane-web`), Google Cloud (OAuth client), GitHub, Mercury.

Coming soon, not in the total:

| Item | Cost | When |
| --- | --- | --- |
| Apple Developer Program | $99/year | Once the D-U-N-S number arrives |
| Azure Artifact Signing, Basic (Windows code signing) | $10/month (confirmed on the Azure invoice) | Started 2026-11-07, on the Mercury card; billed for the full month from creation |
| Stripe | 2.9% + 30¢ per US card charge, plus 0.7% for Billing; Stripe Tax 0.5% only once collecting tax somewhere (threshold monitoring is free) | Per payment, from the first subscriber |

One-time: LLC formation through Northwest $39 plus the Montana filing fee $35, **$74** in all.

New services get added here when they start.

## Paid personally before the LLC

Everything below was paid from personal accounts. Fill in the amounts from the receipts, and keep the receipts together (e.g. a `TrainPane receipts` folder).

| Service | Started | Billing | Paid so far | Receipt saved |
| --- | --- | --- | --- | --- |
| trainpane.com domain (Bluehost) | 2026-10-06 | $25/year | | ☐ |
| Google Workspace | 2026-10-09 | $7/month | | ☐ |
| Render Starter, `trainpane-api` | 2026-10-09 | $7/month | | ☐ |
| Strava subscription on `admin@trainpane.com` | 2026-10-10 | $11.99/month | | ☐ |
| Northwest: LLC formation + Montana filing fee | 2026-10-13 | $74 once | | ☐ |
| **Total contributed** | | | | |

**Decision (2026-11-07): capital contribution.** Nothing is paid back; the total in the table above is the owner's contribution to TrainPane LLC. Fill in the amounts from the receipts to fix the total. The two options were:

- [x] **Capital contribution** (simplest, chosen 2026-11-07): the total is recorded as money the owner put into the LLC. Nothing moves; one line in the records: "Owner contributed $X in startup expenses paid personally, per docs/business.md."
- [ ] **Reimbursement**: the LLC pays the owner back the documented total from Mercury, with this table as the record.

Either way the costs are TrainPane's. A single-member LLC is reported on the owner's return (Schedule C), and costs from before the business started can often be deducted as startup costs (up to $5,000 in the first year).

## Moving each bill to Mercury

Switch every payment method to the Mercury card, and note the date:

- [x] Render: Billing → payment method (2026-11-07)
- [x] Strava: the subscription's payment method on `admin@trainpane.com` (2026-11-07)
- [x] Google Workspace: Billing → payment method (2026-11-07)
- [x] Bluehost: payment method for the domain, and optionally the registrant contact to TrainPane LLC (2026-11-07)
- [ ] MongoDB Atlas, Authgear, Google Cloud: add the card only if a paid tier is ever needed

## Payments

**Stripe**, paying out to Mercury (decided 2026-11-03). Stripe's own payouts work with any US business checking account, so nothing special is needed on Mercury's side, and Mercury's Stripe integration can pull payouts and fees into its transaction categories. How the trial and subscription work in the product is in [platform.md](platform.md#free-trial-and-payments).

Setting up the Stripe account:

- Business type: single-member LLC, legal name TrainPane LLC, the EIN, Northwest's address as the business address if Stripe accepts it (it may ask for a physical address, like Mercury did), and the owner's own details for identity checks (private).
- Payout account: the Mercury checking account.
- Statement descriptor `TRAINPANE` (shown as `LINK.COM* TRAINPANE` under Managed Payments), support email `support@trainpane.com`, website trainpane.com with the terms, privacy policy, refund policy and pricing visible on it (Stripe checks the site before turning on payouts).
- Two-factor sign-in on the Stripe account.

### Sales tax and VAT

Montana has no sales tax, but buyers elsewhere can bring tax obligations:

- **Other US states**: a state can only require collection once sales there pass its economic-nexus threshold (commonly $100,000 a year). A few states also count transactions (often 200 a year), and at one charge a month that's only about 17 subscribers in one state, so the transaction count, not revenue, is the threshold to watch. Whether software subscriptions are taxed at all varies by state. Stripe Tax tracks sales and transactions by state against the thresholds.
- **EU and UK**: VAT on digital services sold to consumers applies from the first sale, with no threshold for sellers based outside them. That means registering (the EU's non-Union OSS scheme, UK VAT) and filing quarterly.

**Decision (2026-11-11): Stripe's Managed Payments, worldwide.** Link (Stripe) is the merchant of record: it works out, collects and remits sales tax, VAT and GST in more than 80 countries, so TrainPane needs no VAT registration and no state sales tax registration, and the price is shown in local currency. In countries Managed Payments doesn't cover, TrainPane would still owe the tax itself. This replaces the 2026-11-03 US-only decision (which needed a Radar rule to block non-US cards, and custom Radar rules need the paid Radar for Fraud Teams, which wouldn't start on the account) and the 2026-11-06 decision to have TrainPane LLC be the seller. Stripe Tax threshold monitoring stays on, though Managed Payments sales are Stripe's to file.

### What $1.99 a month brings in

As of my information (check stripe.com/pricing; Stripe's Managed Payments docs don't state its fee), each $1.99 charge costs about 44¢: 2.9% + 30¢ for the card, 0.7% for Billing and about 3.5% for Managed Payments. Tax is added on top of the price, so it doesn't come out of the $1.99. That leaves about **$1.55** per subscriber per month. The fixed 30¢ is most of it, so the fee share is high at this price (about 22%).

| Covering | Per year | Subscribers needed |
| --- | --- | --- |
| Running costs today | $461.88 | About 25 |
| Plus Apple ($99) and Azure Trusted Signing (about $120) | About $681 | About 37 |

### Income tax

Profit is reported on the owner's Schedule C, with self-employment tax. Once TrainPane is profitable, pay quarterly federal estimates (Form 1040-ES: April, June, September, January) and Montana estimates. Excise taxes (Form 720) don't apply to a software business.
