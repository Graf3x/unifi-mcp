# MCP Apps P6: review triage and backlog

Triage of the open findings from the P6a–P6d reviews (Fable, Astra, Opus), as of 2026-12-10 on `fix/fable-p6-reviews`.

## Merge bar

- **Blocks a merge:** a High or Medium finding about correctness, D9, security or the result budget. In practice that means the view or the text states something wrong, hides an error or an instruction from the user, or breaks its own output.
- **Backlog:** everything else (layout polish, accessibility naming, wording, test-coverage gaps, Lows and nits). It is fixed later in batches, not in the review loop.
- One review and one verification per phase. A verification checks the fixes; it is not a fresh review.
- A defect that recurs across views is fixed once, in `mcp-app-bridge.js` or a shared pattern, not per view.
- Real-host feedback (S0 and owner check B) comes before P6e and P7.

## Done

- [x] **P6c #1 (High):** a formula after a tab or line break inside a CSV cell ran when the copied CSV was pasted into Excel. Fixed in 69a815d: every part after a run of tabs or line breaks gets the same `'` guard as the cell's start.
- [x] **P6d:** all five of Astra's findings fixed (c036a49) and confirmed by the Opus check; that check's L1 (sort button kept a stale scroll) and N1 fixed in a627df2. The check counts as the phase's verification.
- [x] **P6c second-round findings** (delayed refusal stealing the selection or focus, NUL): fixed and verified merge-ready by Astra at ecc2bad.

## Blocks merge

| # | Phase | Finding | Where | Owner |
|---|---|---|---|---|
| 1 | P6c #3 | The copied CSV starts with a BOM; after Text to Columns the first header is `﻿"Time"`. Keep the BOM for the download only. Update H37 and the plan's "BOM and CRLF included" for the clipboard. | `clients.html`, `system-log.html`, `device-diagnostics.html` copy paths | Opus |
| 2 | P6c #2 | Every CSV outcome sentence is written to `#status` at the end of the document, far from the control and often off screen ("Press Ctrl+C to copy" is invisible on the long log). Show it beside the control, keeping one live region; add a self-test that the sentence is in the viewport on the long log sample. Do it once for all four CSV views. | same three views + radios | Opus |
| 3 | P6a #4 | Model context says "6 of 400 clients" while the page says "6 of 44 in this view; 400 in total". Say "6 of the 44 clients in this view (400 on the site)", "(at least 5000 on the site)" for a cut list. Update the two pinned sentences. | `clients.html:251`, `selftest/clients.js:528,858` | Opus |
| 4 | P6a #5 | A network whose details could not be read shows "0 clients" and an empty "Open full view". Send the text's sentence as a note, draw "Clients could not be checked", offer no full view. | `FaqTools.cs:126-127`, `clients.html:271,339,465` | Opus |
| 5 | P6b #7 | The text says "in the last 24 h" for a pinned, older window (`until`). Write "in the 24 h to <time> (console time)"; assert it in `Log_until_pins_the_window_across_pages`. | `DiagnosticTools.cs:67` | Astra |
| 6 | P6b #3 | The view shows the user the note written for the model ("The user can load older events there…"). Keep it as `Narrowing` only; give `Message` a user-voiced sentence or null. Pin both in `Log_view_stays_under_budget`. | `LogViewModel.cs:31-36`, `system-log.html:252` | Astra |
| 7 | P6b #5, #4 | The inline summary hides active filters and sets window-wide counts beside a filtered total; caption the full view's count groups. "Show all" in a host without full screen shows no events (the chips fill the 600 px cap). Collapse event chips to the top 6–8 plus pressed ones, behind a local "Show all N event types". | `system-log.html:196-219, 233, 246-256` | Astra |
| 8 | P6b #6, #1 | No loading message (only dashed borders), no `aria-busy`, and a failed filter call's error appears off screen. Show "Loading…" and errors beside the control used. The inline card is clipped at 320 px with real data, against D12: add `minmax(0,1fr)` / `min-width:0`, give the summary sample a server-shaped time and a long message. | `system-log.html:46, 56, 61, 70, 250, 279-294`; `samples.js:337` | Astra |

**Status: all eight fixed** (d72d492..a435c4c). Fable's verification confirmed 1–7, including a real paste into Excel for #1, and found "Load older" sentences drawn just below the fold for #8. a435c4c fixes that in the shared `statusBeside` helper. All five view self-tests pass, normal and real input; `dotnet test` fails only the 7 ReleaseTests known on git 2.17.

New backlog from that verification:

- [x] On a 394 px phone the log's filters still take 705 px, so the first event row sits at y 967 of 731. *Filters start folded below 600 px. The first whole event and Find fit at 320, 371 and 394 px.*
- [x] The host's own Expand on an unchecked clients answer opens bare column headers and a "Copy CSV" over no rows. *Full screen shows the card's sentence and notes there instead.*
- [x] With event types collapsed and one pressed, the "event: X ×" chip and the pressed chip both show. *A selected event with a count has one pressed toggle. Values missing from the counts still have a remove button.*
- [x] (Same as P6b #2 below) the log full view scrolls sideways at 371–394 px. *The same phone checks include the open filters.*

## Backlog

### Shared (fix once, in the bridge or a shared pattern)

- [x] Focus goes under a sticky header when tabbing up (P6a #1): `scroll-padding-top` of the header's height on whatever scrolls. Applies to every table view. *Done in the bridge (`roomUnderHeaders`) for clients and radios; the other three views have no header over their rows and covered nothing when tabbed through.*
- [x] Focus lost on "Open full view" (P6a #7): focus the filter box or `h1` after moving to full screen. Clients and client path. *The `h1` (a filter box would open a phone's keyboard), from the bridge's `heading`; radios and the system log lost it too and are fixed alike. Device diagnostics already kept it on a port or tile.*
- [x] Focus ring cut at a scrolling box's left edge (P6a #8): `.tablebox { padding:0 4px; margin:0 -4px; }`. *Also the radios' `.radiobox`; the other views cut none.*
- [x] "Sent to Claude." is out of sight on a scrolling document (P6a #6): show the confirmation beside the row's actions too. *With `statusBeside`, refusals and timeouts included, in clients, radios, client path and device diagnostics (which had no confirmation at all). The system log sends no message.*
- [x] Decoration read out in accessible names (P6a #9): `content:"▸ " / ""`, `content:attr(data-label) / ""`. *Clients and radios, with the plain `content` first for browsers without the form. The narrow radios table dropped its Width and Flags headers; they stay for screen readers now. No other view draws text that way.*
- [ ] The copy command is skipped when the frame misreports focus and `navigator.clipboard` exists (P6c #4; Astra verify2's Low is the same root cause). Try `execCommand("copy")` first, synchronously in the click. **Check in owner check B** whether real Claude needs it. *Claude web declares downloads, so its views offer Export CSV and never reach this; desktop and iOS are open.*
- [x] Copy and download feedback wording (P6c #5): touch-specific instruction, "Click in the box, press Ctrl+A…", "Waiting for the host to save the file…" while a download is pending, focus back on the button after a successful copy. *All four CSV views; the copy steps are the bridge's `copyHint`. A laptop with a touch screen (the host says it can hover) keeps the keyboard's words.*

### P6a, who is on the network

- [x] #2 Phone-sized full screen shows less than one client: below 560 px let the page scroll and stop pinning the sort row. Rewrite the four self-test scenarios that pin the old behaviour. *Below 760 px, where the six columns end (#3): 4 whole clients in sight at 394 x 731 once scrolled, from 1.*
- [x] #3 The wide table breaks IP, MAC and type mid-value below about 900 px: `nowrap`, tabular numbers, content-sized columns, raise the six-column breakpoint to about 760 px; self-test at 600 and 760 px. *Columns sized in digits (IP, MAC, type) in a fixed table, so long values still cannot widen it; between 560 and 759 px a client's lines stand two abreast.*
- [x] #10 Narrow layout: a "Sort by" lead-in; Trace path and Diagnose inherit bold weight.
- [x] #11 Wording: "18 clients" on chips; "Show 4 more networks"; the count line's three forms; "the text of this reply" in `ClientsViewModel.cs:67`; Wired / Wi-Fi tokens instead of console types; "Trace path" vs "Trace its path". *"Trace path" in both views, named for its client. The count line has one form, "14 of 44 clients", with "in this view, 400 in total" after it when the view holds part. The server writes the type's plain words; the text answer keeps the console's. The radios note has the same new words for notes left out.*
- [x] #12 Filter: an empty-result row; type and network not searched; bare hex matched only from four characters. *Every column is searched as drawn. Dots count as a MAC's separators only in groups of four, so an address no longer finds MACs.*
- [x] #13 `viaMac` and `subnets` are sent but never drawn: draw them or drop them from the view's copy. *Dropped. Each row already names its device and its network beside its IP, so neither tells a reader more, and a subnet would push the count off a narrow chip; the text still gives the subnets. The view's copy of 300 plain clients goes from 47,199 to 38,447 characters, and a crowded answer keeps whole names where it cut them to 16.*
- [x] #14 Self-test gaps: 18 of 56 accessibility/wording mutations survive. Assert accessible names, add refused and unanswered full-screen requests, one 320 px scenario without touch. *A fresh set of 38 such mutations: 20 survived before, none after. The refused request showed a defect: its sentence stayed on the page after a later try opened the full view (clients, radios, system log), fixed.*
- [x] #15 Records: add the deviations to the P6a plan section; fold the CHANGELOG bullets. *The client table's bullets are one entry under Added; those that also cover other views stay.*

### P6b, system log

- [x] #2 The full view scrolls sideways below about 424 px: `input { width:100%; max-width:25rem }`. *Find takes the available width up to 25 rem.*
- [x] #8 Self-test pins the protocol but little of what the user sees (27 of 30 page mutations survive, including U4 "other" as a filter and U15 "Open full view" inside full view). Add a realistic sample, empty / no-counts / `isError` samples, width checks, touch check, first-row-in-view, focus checks, loading and error states, lifecycle screens. *Nine of ten fresh mutations of the displayed log survived before, none after. Realistic, empty, missing-count and error samples cover the list and lifecycle alongside the phone, focus and loading checks.*
- [x] #9 The count live region repeats itself; write only on change, debounce Find. *Find filters immediately and announces its settled count after 250 ms. Redrawing an unchanged count makes no announcement.*
- [x] #10 "Load older" stays as a dead button at the end of the list. *The button disappears at the end of exact or partial results and at the 1,000-event cap.*
- [x] #11 Focus after × goes to Find; consider focusing the first new row after "Load older". *Removal returns focus to the matching toggle or another filter. Paging focuses the first new Find match, or the count at the end, only while the button still holds focus.*
- [x] #12 Filter groups lack `role="group"` and labels; "×" is read as "times"; inline lists have no caption. *Visible headings name the groups and summary lists. A remove button names the action, filter and value.*
- [x] #13 A filter change clears the Find text silently: keep it or pin the decision. *Keep Find across paging and filter changes in the same window. A new host answer starts with an empty box.*
- [x] #14 The summary mixes the viewer's and the console's time zones. *The window end and events use console time. An unrecognised zone falls back to explicitly labelled UTC for the window end.*
- [x] #15 `until` description says "Omit for now". *The published parameter description explains that omitting it ends the window at the current time.*
- [x] #16 CHANGELOG entry reads as a fix log; mention the 200-character refusal. *One entry describes the log in chat and full screen, the pinned window and the 200-character refusal.*
- [x] #17 README wording ("Claude can pass…", the dev section's `?view=`). *The text answer gives the next call’s window end. The development guide names the view picker and gives the log’s real-input URL.*
- [x] #18 Nits: "Loaded 50 of 1,200", unformatted 1000, "match your search" vs the `search` filter, "Event types" heading, host error wording, answers starting past page 1, stale pinned window, sticky Find, unused `at`. *Loaded and Find counts are formatted, later starts give their offset, errors name the action, and an old window explains how to get newer events. Find scrolls with the page to leave phone rows in sight. Keep `at`: the CSV exports it as UTC.*
- [ ] #18 Extend `ViewTokens.Log` with real event names after owner check B.

### P6c, CSV export

- [x] #6 Docs: a guarded cell shows a leading `'`; Excel may reformat date- or number-like strings; `;` locales and Data > From Text/CSV. D7 should promise "never evaluates a cell" and "numbers stay numbers", not that every cell shows as drawn. *The README and both D7 sections cover guarded text, Excel formatting and comma-delimited import in semicolon locales.*
- [x] #7 Tests: 21 of 49 mutations survive. Add a real-input Copy CSV check with `writeText` refused; hostile samples with an ignorable character before a formula and a formula on a later line; per-range `IGNORABLE` cases. *Six of ten independent mutations of the CSV guard survived the old table cases, none survive now. All four export samples include a hidden prefix and a later-line formula. A real click with both copy methods refused checks the bytes, selection and instructions.*
- [x] #8 Split the CHANGELOG entry; say the file name's time is UTC; update the plan's D7 to match the spec. *Two entries describe the export controls and the spreadsheet data. The filename time is UTC and the plan and spec share the D7 contract.*

### From the review of this batch

Fable reviewed 0f4477c..6d5eb49: approved, nothing blocking. It also found D13 and the log's summary line misdescribed in the plan and spec; both are corrected. All of these are Lows:

- [x] After a refused "Open full view", the host's own Expand leaves "The host kept this view where it is." on the full-screen page (clients, radios, system log, client path; device diagnostics clears it). Fix once, on entering full screen. *The bridge's `fullViewRefusal`, in the four views. No refusal is written once the view is full screen, either.*
- [x] A second question to Claude keeps the first one's "Sent to Claude." beside the buttons while it is pending. *Clients, radios and client path; device diagnostics already cleared it.*
- [x] System log: a selected category or severity shows both its pressed toggle and an "Active filters" chip; only event types show one. *Any value with a pressed toggle shows there only. One without keeps its remove button.*
- [x] System log: removing a search filter, which has no toggle, moves the focus to the first filter button. *To the next remove button, else to the count.*
- [x] System log: an inline card with all four filters at 200 characters is 844 px tall at 320 px, over the 600 px cap. Realistic cases are 227 to 479 px. *The card shortens each filter to 40 characters; full screen has them whole.*
- [x] System log: in a host with a height cap and no full screen, the "Show all" list is cut at the cap, and "Load older" is reachable by keyboard only. *The card says it may be cut off, as the other views do (D12), and "Load older" stands above the list while it is.*
- [x] System log: "Loaded 8 of 9 events" with no "Load older" when a repeated id was dropped (seen in a sample only). *The count adds "1 repeat is not shown."*
- [x] System log: an invalid `hostContext.locale` turns "As of" and the window end into labelled UTC, although the zone is valid. *Clients, radios and client path lost the host's time zone the same way. The bridge now leaves out a locale or time zone the browser does not know, each on its own (D13).*
- [x] Clients: for an answer about one named network, the model context calls that network's count "on the site" (since 74c5514). *"on the network asked about", or "networks" when the name matches several.*
- [x] CHANGELOG: some "Changed" bullets say "no longer" about views that were never released. *Only the device diagnostics view was in v0.14.0; the other bullets are gone or name that view.*
- [x] Self-test H19d failed now and then on a busy machine: it counted the copies' announcements on a listener of its own before that listener had heard them. *It waits for both, then checks that no third comes.*

### From CodeRabbit's review of #64

28 comments on 7687f1d. These six were reproduced and fixed, each with a test that failed first:

- [x] The log CSV's "UTC" column held console time with an offset. *The samples always had true UTC, so no self-test saw it.*
- [x] A path whose last device is not a gateway and gives no uplink was called complete.
- [x] A roamed Wi-Fi client's signal, band and channel showed on its old access point.
- [x] A port the console has down lent its error counts to a connected client's link.
- [x] A port number without its switch's MAC was put on the first hop, or on the next one.
- [x] Client and device records streamed without a length could use up the answer's 32 MB before the path was read. *The device list and the path are now read first.*

The rest are the bot's claims, not yet checked against the code:

- [ ] Bridge: teardown leaves pending requests and the download lock unsettled.
- [ ] Bridge: an `initialize` result without a protocol version or capabilities counts as connected.
- [ ] Bridge: after a download times out, Copy CSV is not offered until the host answers. *D7 keeps the lock on purpose; only the copy path is in question.*
- [ ] `ViewResources.Stamp` reads the clock and the sequence in two steps, so of two calls in one millisecond the earlier can win.
- [ ] Client path: device details without an `id` are accepted as the device asked for.
- [ ] Client path: after choosing A then B, and both failing, A's button stays disabled.
- [ ] Client path: candidates that share a MAC are asked for by MAC, so the same list comes back. Prefer the UUID.
- [ ] Client path: an older copy keeps "Reading port…" after a newer one takes over.
- [ ] Clients: focus can move to another client when rows with the same MAC change order.
- [ ] Device diagnostics: a refused full screen is announced below the height cap.
- [ ] Radios: "The access points online report no radios" ignores access points the view left out.
- [ ] Radios: "Select an access point" shows with no such button, and is missing when only offline ones are listed.
- [ ] System log: once `until` is past the 720-hour limit, Load older and the filters repeat a refused request.
- [ ] README and CHANGELOG: the text does not always list every client; it stops at 40,000 characters.
- [ ] Tests: use `Answer.ResultBudget` in `DiagnosticTests.Log.cs`; measure the whole response in two `DiagnosticTests.cs` budget checks.
- [ ] Tests: `DiagnosticTests.Radios.cs` looks for an echoed argument in escaped JSON.
- [ ] Self-tests: device diagnostics waits for the UTC year, which fails on January 1.
- [ ] Self-tests: device diagnostics answers the previous full-screen request, not the new one.
- [ ] Self-tests: client path and system log assert a refusal before the view has handled it.
- [ ] Self-tests: `readOnce` counts a status hidden from screen readers.
- [ ] Self-tests: the `several` sample answers every candidate with candidate 8's path.

From the review of those fixes (Opus). Its one Medium, hops without a MAC when the device list fails, is fixed with a test. Its Lows:

- [ ] Client path: a roamed client's old access point still reads "Wi-Fi" under "In port".
- [ ] Client path: with no `sw_mac`, the text can name another switch's port under this path without a note.
- [ ] Client path: a `sw_port` of 0 reads "port 0" in the text.
- [ ] Client path: when the path is incomplete and there is no client record, the view leaves out the missing-port note. The text has it.

## Gates before P6e and P7

- [x] **S0, Claude web:** the `ui/initialize` exchange from a real Claude host (devtools). *Recorded in the spec's "Host handshakes": every method the views use is declared, full screen and downloads included.*
- [ ] **S0, Claude desktop and iOS:** the same exchange there.
- [ ] **Owner check B** on a prerelease: clipboard behaviour (P6c #4), real event names (P6b #18), real data shapes.

## At merge time

- Merging the P4i icon branch conflicts in `ViewTests.cs` and `CHANGELOG.md`.
- Regenerate `deploy/SHA256SUMS` afterwards (see CONTRIBUTING).
