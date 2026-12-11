# Marketing

Where to find TrainPane's first users, what to say, and the rules for saying it. Channel research is from 2026-10-13; nothing has been posted anywhere yet. Launch timing is in [roadmap.md](roadmap.md).

## Goal

Find athletes who own a BLE trainer, treadmill or heart-rate strap, get them using it past the 30-day trial, and hear from them when something breaks. Social is a way to recruit and learn first, not a launch-announcement machine.

Measure each campaign by what people do, not reach: trial started → device paired → first workout → feedback or weekly use → subscribed.

## Positioning

> TrainPane shows your live training data from a BLE trainer, treadmill or heart-rate strap in panels you can float over anything else on screen, runs structured workouts, and pushes them to Strava. For Mac and Windows: 30 days free, then $1.99 a month.

Keep every claim true:

- macOS 13+ and Windows 10 (1809)+.
- It reads standard BLE: FTMS treadmills and trainers, cycling power and cadence, heart rate, footpods. Compatibility isn't universal; [trainpane.com/hardware](https://trainpane.com/hardware/) lists what's tested.
- ERG control works on compatible bike trainers. Run plans are display-only: TrainPane never drives a treadmill belt.
- Strava upload works for up to 10 athletes until Strava's review raises the cap; past that, people join a waitlist and can still export TCX.
- Say "compatible with Strava", never anything that sounds like a Strava product.

Don't claim treadmill control, hardware that hasn't been tested, or features that aren't released.

## Audience order

1. **KICKR RUN and FTMS treadmill owners** who want legible live data and structured runs that don't touch the belt.
2. **Indoor cyclists with a smart trainer** who want a lightweight overlay and ERG workouts.
3. **Technical endurance athletes** who like local-first tools and send detailed bug reports.

## Where to post

1. **Start with the niche indoor subs**: r/IndoorCycling, r/wahoofitness and r/treadmills (not r/Zwift, see below). One honest "I built this" post with screenshots in each. These users own the exact hardware TrainPane reads.
2. **Next, the maker and app subs**: r/macapps (ask the mods first), r/SideProject, r/alphaandbetausers and r/TestMyApp. They expect developer posts.
3. **Then forums where the hobbyists are**: the TrainerRoad forum, the Slowtwitch forum and Show HN. indieVelo, now TrainingPeaks Virtual, got early traction on TrainerRoad and Slowtwitch.
4. **Then press**, once there are users and a few rough edges fixed: DC Rainmaker, GPLama, Zwift Insider, smartbiketrainers.com.

Reddit blocked direct access during the research, so most subreddit rules come from search results and third-party rule trackers; the indoor-training subs' rules were read on Reddit on 2026-10-13. Read each sidebar again on the day you post. Member counts are the last published figures (Reddit stopped showing them in September 2025).

### Reddit rules checked 2026-10-13

| Subreddit | Rule on self-promotion | Plan |
|---|---|---|
| r/IndoorCycling | Allowed | Post here first |
| r/wahoofitness | No rules listed | Post, following Reddit's site-wide norms: disclose you built it, no repeat posts |
| r/treadmills | No rules listed | Post, same norms |
| r/Zwift | No rules listed | **Not posting** (decided 2026-10-13): TrainPane overlaps with Zwift (ERG workouts, live data, the trainer's one Bluetooth connection) and Zwift community managers help moderate |
| r/Velo | Self-promotion not allowed | Comment only where someone asks for exactly this |
| r/triathlon | Limited to the Wednesday megathread | Post only in the Wednesday megathread |

Also from rule trackers: r/SideProject removes posts that only link a waitlist or email signup, so link the download (trainpane.com or `/start/`).

### Reddit: indoor training (best fit)

| Subreddit | Size | Why it fits | How to post |
|---|---|---|---|
| r/IndoorCycling | ~6k | "Everything indoor and virtual cycling." Small, but every reader is a target user | Screenshots of panels and overlays |
| r/wahoofitness | ~17k | KICKR, KICKR RUN and TICKR owners; TrainPane is tested on the KICKR RUN | Lead with KICKR RUN and FTMS support, a rare angle |
| r/treadmills | ~27k | Few apps serve treadmill runners with live pace, incline and Strava upload | "An app for your FTMS treadmill on Mac and Windows" |
| r/Zwift | ~105k | Biggest indoor community | **Not posting** |
| r/pelotoncycle | ~855k | Peloton bikes use a private protocol TrainPane can't read | Skip, except threads about the Peloton app with a smart trainer |

### Reddit: broader cycling, running and triathlon

Bigger but stricter; use them for comments and weekly threads, not standalone posts.

- **r/Velo** (~75k): competitive amateurs. Bans self-promotion: comments only, where they genuinely answer a question.
- **r/triathlon** (~285k): bike and run indoors. Self-promotion only in the Wednesday megathread.
- **r/AdvancedRunning** (~484k) and **r/running**: r/running's Rule 3 bans self-promotion; its weekly "Social Saturday" thread is the only lane. It also auto-bans usernames that match the product, so post from a personal account.
- **r/Strava** (~211k): cares about Strava itself. Comments only.
- **r/cycling** (~1.5M) and **r/bicycling** (~1.2M): too broad. Skip until well after launch.

### Reddit: makers and apps

| Subreddit | Size | Rules (per third-party trackers) |
|---|---|---|
| r/macapps | ~256k | Developer posts allowed with mod approval: modmail first. One post per developer every 30 days, right flair and template, disclose you made it, screenshots or a GIF, link the official site |
| r/SideProject | ~260k–868k | Launch posts welcome if you built it. Include build detail: the Swift + Rust + CoreBluetooth story with a Windows port reads well |
| r/alphaandbetausers | ~10k weekly visitors | For tester recruiting: what you're testing, who it's for, what testers get |
| r/TestMyApp | ~4k weekly visitors | Makers test each other's apps; make a clear test request |
| r/IMadeThis | ~25k weekly visitors | Showcase. Write a different post from the r/SideProject one, not the same day |

### Forums

- **TrainerRoad forum**: very active, power-focused indoor riders. Guidelines ban affiliate links and buying or selling, not developer posts. Post once in General and be open about who you are.
- **Slowtwitch forum**: triathletes. The thread "A new Zwift competitor: indieVelo comes out of private beta" is the template.
- **Zwift Forums**: "Do not post advertising", and no third-party category. Not posting, same reason as r/Zwift.
- **Show HN**: the tech story is the hook (SwiftUI + Rust core, decoding FTMS and Zwift Ride over BLE). It brings developer-athletes who report good bugs.
- **MacPowerUsers forum**: developers post their own apps for feedback there.

### Other places

- **Strava club**: a TrainPane club; check whether uploads can show "TrainPane" as the app, which is free promotion on every activity.
- **Facebook groups** for KICKR, Zwift, indoor cycling and treadmill owners: most need admin approval for promotional posts, so ask first.
- **Discord**: Zwift team and club servers, TrainerRoad and TPV community servers. Join and take part before linking anything.
- **YouTube and Twitch indoor-cycling streamers**: the overlay panels are the hook. Offer a few of them an extended trial.
- **Product Hunt and BetaList**: a one-day spike of general tech users. Save for a polished public launch.

### Press and reviewers

- **DC Rainmaker**: covers independent indoor apps, including indieVelo's launch and acquisition.
- **GPLama** (YouTube): indoor trainer tech; KICKR RUN and FTMS treadmill support is the angle.
- **Zwift Insider**: third-party tool roundups. Pitch TrainPane as a companion ("see your data alongside Zwift"), not a competitor.
- **smartbiketrainers.com** and **BikeRadar**'s indoor roundups: seasonal app lists. Pitch before winter.

## What to post

Every post has one audience, one point, real proof and one call to action (usually: download it free at trainpane.com).

| Kind | Proof | Example |
|---|---|---|
| Live data | The real app with a paired device | "What the overlay shows over a full-screen video while the treadmill runs" |
| Safety by design | A limit and the reason for it | "Why run plans show a pace target but never drive the belt" |
| Structured workouts | A real plan running | "Why the interval clock pauses when the treadmill stops" |
| A question for owners | A narrow question | "KICKR RUN owners: which number do you lose when Zwift is full screen?" |
| Invitation | Who it's for and what they get | "Mac or Windows + a BLE trainer or treadmill: 30 days free" |

Roughly: invitations never outnumber useful demonstrations.

**Instagram**, if used: two Reels or carousels a week from real app recordings. The first frame answers a real question; the caption goes situation → what the app does → the caveat → one link; accurate alt text; any AI-generated media marked as such and never passed off as the app.

**Reddit**: at most one contribution a week. Take part without links where you have something to add; when a post or answer does link, say "I'm building TrainPane" first. Stop in any community after a removal or a moderator's objection.

## Rules

- Every external post is written and approved by a person and posted by hand. No reply bots, auto-DMs, automatic comments, votes or follows, and no cross-posting.
- Post from a personal account, not one named TrainPane, and disclose that you built it in the first line.
- Lead with a GIF of the panels and overlay; name the hardware tested, as listed on [trainpane.com/hardware](https://trainpane.com/hardware/).
- Never claim compatibility, safety or Strava capability beyond what the app does today.
- Never publish a user's workout data, session log, likeness or quote without their permission. No health data, logs or tokens in marketing analytics.
- Indoor season is October to March: this is the best window of the year.

## Sources

- [r/IndoorCycling stats](https://gummysearch.com/r/IndoorCycling/) · [r/Zwift](https://gummysearch.com/r/Zwift) · [r/treadmills](https://gummysearch.com/r/treadmills) · [r/wahoofitness](https://gummysearch.com/r/wahoofitness) · [r/macapps](https://gummysearch.com/r/macapps) · [r/Strava](https://gummysearch.com/r/Strava) · [r/Velo](https://gummysearch.com/r/Velo) · [r/pelotoncycle](https://gummysearch.com/r/pelotoncycle) · [r/triathlon](https://gummysearch.com/r/triathlon) · [r/AdvancedRunning](https://gummysearch.com/r/AdvancedRunning) · [r/SideProject](https://gummysearch.com/r/SideProject)
- [r/running rules and FAQ](https://lr.sudovanilla.org/r/running/wiki/faq)
- [r/macapps self-promotion rules (Thread Otter)](https://www.threadotter.com/subreddit-rules/macapps)
- [Self-promotion rules by subreddit (soar.sh)](https://www.soar.sh/blog/self-promotion-rules-by-subreddit-database) · [Best subreddits for indie hackers (saascity)](https://saascity.io/best-subreddits-for-indie-hackers)
- [TrainerRoad forum guidelines](https://www.trainerroad.com/forum/guidelines) · [indieVelo on TrainerRoad forum](https://www.trainerroad.com/forum/t/indie-velo-workout-integration/94638) · [indieVelo beta on Slowtwitch](https://forum.slowtwitch.com/t/a-new-zwift-competitor-indievelo-comes-out-of-private-beta/824298)
- [Zwift Forums community guidelines](https://forums.zwift.com/t/community-guidelines/4057) · [Zwift Forums categories](https://forums.zwift.com/categories)
- [DC Rainmaker: TrainingPeaks acquires indieVelo](https://dcrainmaker.com/2024/10/trainingpeaks-acquires-indievelo.html) · [BikeRadar indoor tech roundup](https://www.bikeradar.com/features/tech/whats-new-indoor-cycling-winter-2024)
- [MacPowerUsers example dev post](https://talk.macpowerusers.com/t/trying-this-again-not-a-spammy-ai-workout-app-would-love-feedback/46477)
- [Reddit Rules](https://redditinc.com/policies/reddit-rules) · [Reddit Pro organic engagement guide](https://redditinc.com/hubfs/Reddit%20Inc/Content/Reddit%20Pros%20organic%20playbook.pdf) · [Meta: Instagram content publishing](https://developers.facebook.com/documentation/instagram-platform/content-publishing/)
