# Jarvis design playbook

The single reference for how the Jarvis app looks, moves and reads. Read it before any UI change in `apps/mobile`, and update it in the same change when you add or change a token, component or pattern. Mockups live in [mockups/](mockups/README.md).

Precedence: the owner's own words, then this playbook, then your own taste.

## 1. Principles

1. **Lead with what needs you now.** Every screen opens on its most useful thing: Right now, who is waiting, what is due. Settings and long lists come after.
2. **Every smart card says why and can be put away.** Inferred content has a reason line ("From your calendar") and a way to dismiss it (Not now, Fewer like this, Not useful). Dismissals are remembered server-side (`POST /home/context/dismiss`).
3. **Jarvis never acts silently.** Drafts and quick replies fill a composer and wait for Send. Accepting a routine saves a draft and never switches it on. Sensitive agent actions go through approvals.
4. **One focal element per screen.** Only one dark or saturated surface at a time (the Right now card on Home). Everything else is calm surface on canvas.
5. **Motion has meaning.** Things move to show where they came from, what changed, or that Jarvis is working. Never for decoration.

## 2. Tokens

All colours come from `JarvisColors.of(context)` (`apps/mobile/lib/theme.dart`). Do not write `Color(0x…)` literals in `lib/features/`. The fixed exceptions are the Right now card's moment palettes in `features/home/right_now_card.dart` (the dark "soon" card and the wind-down navy), which are deliberate brand moments.

| Token | Light | Dark | Use |
|-------|-------|------|-----|
| `canvas` | `#f7f7fa` | `#0f0f14` | Page background |
| `surface` | `#ffffff` | `#18181f` | Cards, sheets, the tab bar |
| `surfaceMuted` | `#efeff4` | `#202029` | Secondary buttons, fields, chips |
| `surfaceRaised` | `#e5e5ee` | `#2a2a35` | Pressed or raised surfaces |
| `outline` | `#e6e6ec` | `#26262f` | Hairlines, dividers |
| `outlineStrong` | `#d3d3de` | `#363642` | Borders that must show |
| `ink` | `#16161d` | `#f2f2f7` | Primary text, primary buttons |
| `inkSoft` | `#5a5b68` | `#a9aab8` | Secondary text |
| `muted` | `#656675` | `#8f90a0` | Tertiary text, caps labels (≥ 4.5:1 on every surface) |
| `onInk` | `#ffffff` | `#0f0f14` | Text on `ink` |
| `accent` | `#5b4ef0` | `#8f86ff` | Links, counts, selection, Jarvis |
| `accentDeep` | `#4338ca` | `#c4c0ff` | Text on `accentSoft` |
| `accentSoft` | `#eeedfe` | `#221f45` | Selected rows, quick-reply chips |
| `rose` | `#b8a9f5` | `#c9bdfb` | Relationship tag fills and icons (a lilac, despite the name) |
| `roseText` | `#6d5bd0` | `#c9bdfb` | Relationship tag text; `rose` is too light to read as text on light surfaces |
| `warning` / `warningSoft` | `#b45309` / `#fcf3e6` | `#fbbf24` / `#3a2a12` | Overdue, due now, battery |
| `danger` / `dangerSoft` | `#dc2626` / `#fcebeb` | `#f87171` / `#3a1c1c` | Destructive, errors |
| `info` / `infoSoft` | `#2563eb` / `#e7eefd` | `#7aa2ff` / `#1a2347` | Tasks, neutral info |

`success` is the accent on purpose: done is calm, not green. `violet` and `sky` are only for the orb and name gradient.

**Radii.** `JarvisRadii` gives sm 8, md 14, lg 20 and xl 26. `tileRadius` (`features/tiles/tile_card.dart`) is 24 for Home cards. Chat rows and chips use 18 and 999 (a pill). Hero cards use 28.

**Shadows.** `JarvisShadows.soft(brightness)` for cards on canvas. Avoid borders and shadows on the same element.

**Material controls.** Checkboxes, radios, sliders, switches, segmented buttons, date and time pickers, menus, dropdowns, scrollbars, badges, expansion tiles and snackbars are themed once in `buildJarvisTheme`; use them as they are rather than restyling per screen. `IconButton.filled` takes its on-colour from the icon-button theme, so give a filled icon button an explicit ink/onInk style. Status colours come from `statusStyle(status, JarvisColors.of(context))` so they follow dark mode.

## 3. Type

Geist for everything (`JarvisType`, `theme.dart`).

| Role | Style |
|------|-------|
| Page title | `JarvisType.displayOf` 34 w700, letter spacing −1.2 (Chats, Settings) |
| Home greeting | 30 w700, letter spacing −1 (26 below 360pt wide). Clamped to 1.3× text scale |
| Card title / section | 20 w600, letter spacing −0.5 ("Needs you", "Jarvis noticed") |
| Row title | 15.5–16 w600, letter spacing −0.25 |
| Body | 15 / 1.4; 14.5 in previews |
| Meta | 13–12.5, `inkSoft` or `muted` |
| Caps label | `JarvisType.capsOf`: 11 w600, letter spacing +1, uppercase ("WAITING ON YOU") |
| Big numerals | `JarvisType.clock`, or 30–34 w700 with `FontFeature.tabularFigures()` |

- Times and counts always use tabular figures.
- **Times are on the 24-hour clock everywhere** ("18:05"). Format through `clockOf(context, dt)` / `timeOfDayLabel(context, t)` in `schedule_format.dart`, never by hand or with `TimeOfDay.format`; time pickers pass `builder: use24HourClock`. `friendlyWhen` gives "Today 18:00" and takes `inSentence: true` after other words ("next tomorrow 09:00"). Pickable dates read `friendlyDate` ("Tomorrow · Mon, Nov 9").
- Long day headings are day-first: "Sunday 8 November" (Home, Today, Journal), short ones "Wed 5 Nov".
- Give every `TextButton` / `FilledButton` `textStyle` an explicit `fontFamily: 'Geist'`. Without it, screenshots render black boxes.
- Long titles wrap at word boundaries. If one word cannot fit, shrink with `FittedBox(fit: BoxFit.scaleDown)` rather than break it.

## 4. Layout

- Content max width is 640 on Home and Chats (`ConstrainedBox`), and 808 for shell notices. Side padding is 16.
- Minimum tap target is 44×44.
- **Everything must work at 320pt wide and at 2× text** (`test/screenshots/ui_polish.dart`) without overflow:
  - button groups that may not fit use `Wrap`, not `Row`;
  - text next to fixed-width controls goes in `Expanded`/`Flexible` with `maxLines` and an ellipsis;
  - tags that sit beside a title are `Flexible` and only as wide as their label (`ChatTag`).
- **Text scaling:** body text follows the system size fully. Only display headings clamp (greeting 1.3×, day line 1.6×, 3 lines).
- **Nothing overflows at 3×.** `layout_audit.dart` (`large-text`, 320pt wide) and `ui_polish.dart` fail on any overflow at the largest accessibility size. In a `Row`, text that can grow is `Flexible` or `Expanded` and ellipsizes; a title next to an action uses `Wrap` so the action can drop under it; a line with a button stacks when `textScalerOf(context).scale(1) >= 1.5`; every `DropdownButtonFormField` sets `isExpanded: true`. A row of icon actions under a message (Copy, rate, ⋯, Try again) is a `Wrap`, so the last action drops to a second line instead of being clipped at 320pt and 3×.
- Section rhythm on Home is 20–28 between sections and 8–14 inside a card.
- Wide layout (≥ 900): a navigation rail, a list pane, and a detail pane. A WhatsApp chat linked to a person adds the About panel (320 wide) when the pane is ≥ 860 (`PersonPanel.fits`).

## 5. Motion

Tokens are in `ui/motion.dart`. Durations: `JarvisMotion.fast` 150, `base` 220, `slow` 380. Curves: `standard` (ease out), `emphasized`, `exit`. Springs are in `ui/effects.dart`: `JarvisSprings.soft` (sliding indicators) and `pop` (badges).

| Need | Use |
|------|-----|
| Section or row entrance | `FadeSlideIn(index:)`, first load only, staggered by index |
| Content that changes in place | `MotionSwitcher(resize: true)` keyed by the content's id |
| Height changes | `MotionSize` |
| A badge or count appearing | `PopIn` |
| Something just arrived | One `Sheen` pass, plus a fading `accentSoft` wash (Chats rows) |
| Changing numbers | `RollingNumber` |
| Anything tappable | `PressFeedback(scale: .95–.985)` |
| Swipe actions | `SwipeActions` (spring snap back) |
| Page or tab changes | `PageSwitcher` |
| Jarvis busy | `TypingDots`, `JarvisOrb(thinking:)` |

Rules:
- At most two things move at once. Nothing takes longer than 380 ms except live loops.
- Loops (typing dots, the breathing orb) run only while Jarvis is actually busy.
- `JarvisMotion.of(context, d)` returns zero when the system asks for reduced motion. Every custom animation checks `JarvisMotion.reduced(context)` and becomes instant or a 150 ms fade.
- A resolved row slides out (`exit`, 150) before its space closes (`MotionSize`, 220).
- Light haptics on actions (`HapticFeedback.lightImpact` / `selectionClick`), medium on long-press. Completing something (done, talked, decided) is `lightImpact`; toggles, pins and pickers are `selectionClick`.
- In tests, use reduced motion or `settle()` loops; never `pumpAndSettle` on screens with live loops.

## 6. Components

Reuse before you build. All of these live under `apps/mobile/lib/`.

| Component | File | For |
|-----------|------|-----|
| `SurfaceCard`, `SectionHeader`, `GroupedSection` | `ui/jarvis_ui.dart` | Cards and grouped lists |
| `EmptyState`, `ErrorState`, `LoadingState`, `SkeletonList`, `InlineNotice` | `ui/jarvis_ui.dart` | Empty, error, loading and notice states |
| `StatusPill`, `StatusChip`, `SegmentedPills`, `HeaderAction`, `CircleIconButton`, `ToolbarCapsule` | `ui/jarvis_ui.dart` | Controls |
| `EdgeFade`, `HeroGlow`, `ContentWidth`, `PageTitle` | `ui/jarvis_ui.dart` | Layout helpers |
| `showJarvisConfirm`, `showJarvisDialog` | `ui/jarvis_ui.dart` | Confirmation (never the platform dialog) |
| `JarvisOrb` | `ui/jarvis_orb.dart` | Jarvis's presence; `ProfileOrb` in `features/chats/chat_row.dart` tints it per assistant profile |
| `ChatRow`, `ChatRowAvatar`, `ChatTag`, `UnreadCount` | `features/chats/chat_row.dart` | Chat lists, tags, count pills |
| `QuickReplies` | `features/chats/quick_replies.dart` | Up to three suggested replies; tapping fills the composer |
| `TypingDots` | `ui/typing_dots.dart` | Jarvis is writing |
| `RightNowCard`, `showWhySheet` | `features/home/right_now_card.dart` | The one leading card on Home |
| `NeedsYouCard` | `features/home/needs_you_card.dart` | Things waiting on the owner |
| `LearningCard`, `LearningSeenStore` | `features/home/learning_card.dart` | "Jarvis is learning": what Jarvis changed about itself this week, each line with the step that reverses it |
| `notificationLook` | `features/notifications/notification_presentation.dart` | Caps label, icon, tone and next step for each notification type |
| `NoticedCard`, `EveningCard`, `DayOneCard`, `BriefCard`, `AskBar` | `features/home/` | Home sections |
| `JarvisHomeChangeCard`, `HomeCardsEditor` | `features/home/home_layout_cards.dart` | "Jarvis changed Home" with its reason, Keep it and Undo; the card switches and "Ask Jarvis to arrange it" in Customize Home |
| `HeroCard`, `FeatureRow`, `PillAction`, `GroupLabel`, `SoftButton`, `InkButton` | `ui/feature_kit.dart` | The vocabulary for feature screens. One `HeroCard` (ink card, caps label, headline, optional segmented progress, footer) leads the screen; everything under it is `FeatureRow`s (icon badge, caps caption, title, detail, trailing, pill actions; entrance stagger; stacks under the text at large sizes) grouped by a `GroupLabel` (caps, optional count). Actions are `PillAction` (ink when primary, tonal otherwise, `compact` for several per row, `onDark` on a hero). Never bare `TextButton`s in cards. |
| `PersonPanel` | `features/whatsapp/person_panel.dart` | About a person, beside a chat on wide screens |
| `SourceRow`, `SourcesPanel` | `ui/source_row.dart`, `features/entities/sources_panel.dart` | One row for supporting evidence: source name, kind, date and Open; a deleted source reads "Source no longer available" with no link. Used by memories, decisions and generated documents |
| `quietCounter` | `ui/jarvis_ui.dart` | Every `maxLength` field's `buildCounter`: no counter until the last fifth of the limit, warning colour at the limit |
| `SearchClearButton` | `ui/jarvis_ui.dart` | The × in a search field's `suffixIcon`; shows only with text and resets the results |
| `PhotoViewerPage` | `features/chat/chat_photos.dart` | Full-screen photo: pinch or double-tap to zoom, double-tap again to fit |
| `UnsavedChangesGuard`, `SubmitState` | `ui/unsaved_changes_guard.dart`, `ui/submit_state.dart` | Editors ask Keep editing / Discard only when values changed, and run their save inside the editor so a failure keeps the input and shows beside it |
| `UiSurfaceCard`, `DockedSurfaceBar` | `features/chat/generative_ui.dart` | Cards Jarvis renders with RenderUi. An open question docks in the composer's place (`pinned`); `DockedSurfaceBar` keeps it in view while the owner types instead |
| `showModelPicker` / `ModelPicker`, `showModelSlotSheet`, `speechPreviewPlayer` | `features/settings/models/` | Choosing a model for one purpose: the picker lists only models that fit the purpose (search, capability `FilterChip`s, sort menu, unit price per kind, the current choice in `accentSoft` with a check, unavailable models dimmed with the reason); the slot sheet holds provider pills, the model, reasoning effort or voice with a spoken Preview, and fallbacks. Tests replace `speechPreviewPlayer` |
| `SurfaceBlocks`, `SurfaceTag`, `SurfaceChoiceChip` | `features/chat/generative_ui_blocks.dart` | Custom cards Jarvis composes from blocks (stats, progress, bars, steps, pairs, chips, callout, heading, text, divider, columns); item tags; chip answers for short choice fields |

## 7. Patterns

- **Right now card.** One slot at the top of Home that morphs between `soon` (countdown), `brief`, `battery` and `wind_down` (tomorrow). It has colours per moment, at most two actions, a reason line, and a Why sheet with the facts plus Not now / Fewer cards like this. It replaces Next up only when the server sends a hero (`/home/context`).
- **Needs you.**
  - Order: approvals, then due reminders, then people waiting, then tasks, then suggestions from Jarvis's own improvement loop, then catch-ups.
  - A suggestion row ("Switch on “Trains”") always puts its two buttons (Not for me, and the server's accept label) under the text, since server-worded labels rarely fit beside a title. Every row stacks its buttons from 1.5× text and then gets up to three lines of title.
  - People are ranked by `waitingOnYou` (`features/home/home_insights.dart`): close people first, then how far past your usual reply time, then who has waited longest. The Ask bar and the Chats "Waiting on you" section use the same ranking.
  - The card shows 3 rows, picking the first of each kind before any second one ("Show N more").
  - The first one-to-one chat gets quick replies.
  - An empty card collapses to "You're all caught up".
- **Jarvis is learning.** Below the brief, a calm card (never the dark focal style) lists up to three things Jarvis changed by itself in the last 7 days (a learned or retired skill, a lesson, a memory it saved), each with Undo, Turn on or Open, and "N changes this week". Decisions only the owner can make are not here; they are Needs you rows. "Got it" and "Learning ›" mark everything up to now as seen on this phone (`LearningSeenStore`, cleared on sign-out), so the card returns only when something new happens. Board: [mockups/home-self-improvement.html](mockups/home-self-improvement.html).
- **Notifications.** Each row says what kind of thing it is in a caps label above the title (`notificationLook`: "JARVIS LEARNED", "APP READY TO SWITCH ON", "REMINDER"), with a tinted icon in the type's tone, the body, the time and the next step tapping takes ("Review in Learning ›"). Delivery details sit behind a quiet ⓘ, which joins the time line from 1.5× text. A new notification type gets an entry in `notificationLook` and, when it has a destination, in `notification_routing.dart`.
- **Play (game screens).** One `HeroCard` with the level as its caps label, points as the title and a 10-segment bar for progress through the level. Bets and quests are `FeatureRow`s with the reward as an `accentSoft` pill on the right ("Beat it 81", "+30"); the boss quest alone uses `warning` for its icon. Settled and finished rows go quiet (finished quests struck through). Comparisons with the past self draw *you* in `accent` and *the ghost* in `outlineStrong`, each bar labelled and valued, so they never differ by hue alone. Calling off a bet confirms first.
- **Know me and Talk differently.** Same vocabulary as Play: one `HeroCard`, then `GroupLabel` sections of `FeatureRow`s. Train Jarvis is one content-sized card at a time (never a full-height card), centred a little above the middle, with Wrong / Outdated / True as pills under it; swiping right is True and left is Wrong. The map of the unknown shows each person or project as a chip with filled dots for what is known (`accentSoft` when complete). Trust rungs say how far to the next level with a thin progress bar; handing over always confirms. Starting a special chat that needs input opens a bottom sheet whose start button stays disabled until the required field is filled.
- **Discover and the museum.** Today's collision is the screen's `HeroCard`: the shared words as the title and the two sides as translucent panels inside it (oldest first), with Explore in chat (`onDark` primary) and Another one. Duel rows put the score on the right in tabular figures (yours first). The museum is a `PageView` of rooms with a dot indicator; each exhibit is a surface card with a thin `outlineStrong` inner frame, the value large in `accentDeep`, the description in italics like a museum label, and the date as a caps label. Two columns from 520 wide unless text is enlarged.
- **Jarvis arranges Home.** Home is the owner's, and Jarvis changes it only when asked in chat. A change Jarvis made shows once, right above the tiles, as a calm surface card (never the focal style): caps label "JARVIS CHANGED HOME", Jarvis's one-line reason, and Keep it (ink) and Undo (tonal) as compact `PillAction`s in a `Wrap`. It is a live region so screen readers announce it. Customize Home lists "Order and cards": every section (Needs you, the cards and "Tiles") in one surface group in Home's order, each with a drag handle (Phosphor `list`) on the left (48pt), its name, and a switch on the right for cards that can be hidden; Needs you and Tiles say "Always shows" / "Your tiles" under the name instead, so the row never overflows at large text. Then the Ask suggestions switch on its own, a hint that the greeting and Ask bar stay on top, and "Ask Jarvis to arrange it".
- **Models and voice.** Settings → Models has two groups: Providers (a `FeatureRow` each, caption "Recommended · Connected", health with latency as the detail, Add key / Check / Replace key / Remove as compact pills; Codex shows its managed CLI version) and "What each model does" (one row per purpose, caption "Purpose · Provider", the model as title, effort, voice and fallbacks as the detail, Test as a pill; unset optional purposes are quiet and say what they fall back to). Keys are entered in a sheet, obscured, and never shown again. Settings → Voice leads with the engine choice: selectable cards (`accentSoft` with an `accent` border when chosen), and an engine that is not ready says what is missing in `warning` with an info icon instead of being hidden. Measured latency is a card of labelled bars against a target line, with the median in tabular figures; a bar past its target turns `warning`, and every bar has a spoken label with the value, the target and met/missed. Board: [mockups/models-and-voice.html](mockups/models-and-voice.html).
- **Jarvis noticed.** One insight at a time (swipe or dots), with evidence and an optional confidence bar. Its actions: Set it up (draft routine), Say hi (opens the chat), Plan a message, and Not useful.
- **Evening (from 18:00) and day one.**
  - The evening card (your day plus tomorrow) replaces the brief.
  - The day-one card (getting to know you, what each connection unlocks, and the brief time) replaces Get started while fewer than two of calendar, WhatsApp and People are connected.
- **Chats.**
  - Filters are For you (Waiting on you, With Jarvis with reminders bundled, Quiet with busy groups folded), All (by day, pinned headers), Unread, Jarvis, WhatsApp and Groups.
  - Rows are two lines plus an optional context line. Relationship tags come from People, and drift ("Quiet lately · you usually talk weekly") shows only on read chats.
  - Hold a chat to preview it: a blurred backdrop, the last message, the catch-up, quick replies and four actions.
  - Press ⌘K / Ctrl+K to search.
- **Questions from Jarvis (docked card).** When Jarvis asks a question with a card (choice or form), it docks above the keyboard in the composer's place, ChatGPT-style:
  - the keyboard closes when a new question arrives, and the transcript stays scrolled to the latest message;
  - options are equal rows in one rounded `surfaceMuted` group: number badge (hidden from 1.5× text), title, optional subtitle, ↗. One tap answers; there is no filled "first" option;
  - the pencil in the header ("Type an answer instead") folds the options into a `DockedSurfaceBar` above the composer and focuses it; Options brings them back;
  - the ✕ in the header and on the bar ("Dismiss card") closes the card without answering: it folds to a "Dismissed" receipt at once and the composer returns (it comes back with a note if the server cannot be reached). Sending a message while typing over a card closes it the same way, since that message is the answer;
  - while a turn is still running, the composer stays under the card so Stop is in reach;
  - an answered card collapses to a one-line "Answered" receipt that shows the answer ("Hard push", "Monday, Friday"; secrets read "Saved securely");
  - multi-select rows toggle a check and fill `accentSoft`; Done sends them all. Short choice fields (up to 5 options) are chips, longer ones a menu; sliders show their value in `accentDeep` with tabular figures; dates and times open the platform pickers;
  - tapping the transcript closes the keyboard.
- **Cards Jarvis composes (custom blocks).** A card that only shows something (a week summary, a bill list) stays readable in the transcript and never folds. Blocks use the tokens only: stat tiles on `surfaceMuted` (two a row, an odd last one full width, one a row from 1.5× text), progress and bars grow once with `JarvisMotion.slow` (instant with reduced motion), callouts take a tone's soft colour, columns stack below 150pt each or at large text. Up/down deltas pair an arrow icon with colour, never colour alone. Gallery: `test/screenshots/generative_cards.dart`.
- **People everywhere.** A chat linked to a person shows the relationship in Chats rows, Needs you, the hold preview, the chat header (instead of your own number) and the About panel.
- **Navigation (built: the two-piece dock).** See [mockups/home-header-nav.html](mockups/home-header-nav.html). `JarvisTabBar` in `features/shell/jarvis_tab_bar.dart`:
  - two floating glass pieces, a capsule for Home / Chats / Everything / You and a separate orb button (`dock-capsule`, `dock-orb`);
  - the open tab is a solid pill with its name; the others are icons, every tab at least 44 pt. If the name does not fit beside three icons (320 pt phones, large text) the pill keeps only its icon; labels scale at most 1.4×;
  - scrolling a list down folds the capsule to the open tab (`dockCompactAfterScroll`); scrolling up, reaching the top or tapping the folded tab unfolds it;
  - one contextual strip above the dock (`dock_strip.dart`), priority: Jarvis writing, then a reply that finished while away, then the top Needs you item (an approval, or the first chat waiting on you). Home shows Needs you itself, so the strip skips it there. × hides a strip until something newer replaces it; opening its destination or resolving it removes it;
  - tapping the tab you are on scrolls it to the top; every tab reopens where it was left, with its Chats filter and searches (`TabMemory`);
  - Chats shows the unread dot. Hold-the-orb-to-talk and the Home amber dot are still to do.

## 7b. Forms and lists

- Prose fields set `textCapitalization: sentences` (names: `words`); search fields set `textInputAction: search` and a `SearchClearButton`; scroll views under a search field use `keyboardDismissBehavior: onDrag`.
- Quick-entry fields (list items) keep the keyboard up after each add (`onEditingComplete: () {}` and refocus).
- Removing something with a swipe offers Undo in the snackbar. Snackbars replace the current one (`..hideCurrentSnackBar()..showSnackBar(...)`) rather than queueing.
- List screens refresh with `OrbRefresh`; keep the content on screen while the reload runs.
- Copying to the clipboard always confirms: a snackbar ("Draft copied"), or for something shown once, the Copy button turns into "Copied" with a check.
- Overflow menus (`PopupMenuButton`) use the Phosphor `dotsThree` icon and a tooltip naming what they act on ("Goal actions"), never the default "Show menu".
- App bar titles are always `PageTitle`, so a long name shrinks rather than being cut.
- `showJarvisConfirm` gives a medium haptic on a destructive confirm and a light one otherwise.
- Counts use the singular for one ("1 file", "1 step done"); hide a chip whose count is zero.
- Two-series charts never tell series apart by hue alone: the second series is a neutral tone, and success is the accent, so never pair `success` with `accent`.

## 8. Copy

- Write from the owner's side: "Rosa is waiting · 14 h", not "unanswered inbound".
- Buttons say what happens: Reply, Set it up, Done, +10 min, Not now. Toasts confirm it: "Saved as a draft routine. Turn it on in Routines."
- Reason lines are plain facts: "From your calendar", "Seen 4 of your last 5 Fridays".
- No apologies and no exclamation marks in UI text. Use typographic quotes (“ ”) in UI strings.
- Never show raw exception text; say what failed and what to do. `ErrorState` already says "Jarvis couldn’t load this", so its message reads "Could not load your files." (`errorDetail` strips a repeated "Jarvis could not"). Errors say what failed and what to do: "Could not save the brief time".
- Short hints that fit beside buttons: "You reply in ~18 min".

## 9. Accessibility

- Every custom tappable has a `Semantics` label (and `button: true`), and decorative children use `excludeSemantics`.
- Give buttons with a long visible text and subtitle a short label too. The web recorder (`tool/record_web.mjs`) taps by accessible name, so use unique names.
- Check contrast in both themes. Never put information in colour alone; pair it with text or an icon.
- 48dp targets (Android's minimum; iOS asks 44pt) and the text-scale rules in §4. `test/accessibility_guidelines_test.dart` checks contrast, both target sizes and labels on the main screens in both themes; keyboard focus order and activation are in `test/keyboard_navigation_test.dart`.
- **Announce what changed.** `InlineNotice` with the `danger` or `success` tone is a live region, so VoiceOver reads a save failure or confirmation as it appears. Use those tones for results of an action, `info`/`warning` for standing state (they stay quiet).
- **Privacy cover.** Jarvis is blurred in the app switcher by default, with or without the Face ID lock (More → Face ID lock → Hide in app switcher). The cover never asks for Face ID; only the lock does.
- **Pinned primary controls.** On full-screen sessions (voice) the End and Mute buttons sit outside the scroll area, so growing captions, cards or 3× text never push them off screen. Captions can be hidden mid-call.
- **System share.** Messages offer Share (long-press on yours, the ⋯ menu on replies) through the phone's own share sheet via `features/chat/share_text.dart`; tests replace `textSharer`. Files already open through the system "Open in" sheet.
- **Both languages.** New user-visible strings go in `lib/l10n/app_en.arb` and `app_nl.arb` and are read with `context.l10n`; Captures and the switcher cover are done, older screens still use literal English.

## 10. Workflow

1. **Mockup first** for a new screen or a visible redesign. Write an HTML board in `docs/design/mockups/`, publish it as an Artifact for review, and record the decision in `mockups/README.md`.
2. **Build** with tokens and components from this playbook. Add new tokens to `theme.dart`, not inline.
3. **Verify** (see `AGENTS.md`):
   - `flutter analyze` and `flutter test`.
   - The screenshot suites: `test/screenshots/app_screenshots.dart` (add a case for every new state), `ui_polish.dart` (320–430pt, 1× and 2× text, light and dark) and `layout_audit.dart`. Look at the PNGs in `apps/mobile/build/screenshots/`.
   - A web recording: `flutter build web -t tool/ui_preview.dart --profile`, then `node tool/record_web.mjs --steps "A;B;C"` (separate steps with `;`). A step `scroll:600` scrolls; `type:play` types into the focused (or first) text field, so a feature can be opened through Everything's search. Of several partial name matches the recorder taps the smallest, the row rather than its container.
   - Send the screenshots and video.
4. **Format only the files you touched** (`dart format <files>`), never all of `lib/`.
5. **Update this playbook** when you add a token, component or pattern.

## 11. Ongoing proactive work

- Responsibilities use the existing HeroCard and FeatureRow vocabulary: next action first, then source-backed findings, steps, current sources and action history.
- `HeroCard.maxTitleScale` optionally clamps only its display heading (1.3× on responsibility details); body text keeps the full system size.
- Saving tracks work; enabling periodic checks is a separate, explicit action. Suggestions remain labelled as suggestions until accepted.
- Pause, stop and resolve are distinct. Resolving is an owner decision, never inferred from an incoming reply.
- Learned check-frequency changes show the reason and an Undo that preserves later edits. Board: [mockups/proactive-work.html](mockups/proactive-work.html).
- Cadence, owner-local quiet hours, check budget and optional interruption limit live in the editor's expandable settings. History rows expand to show their trigger and before/after evidence; earlier preparation remains available as history.

- Calendar capacity is opt-in and uses owner-selected hours and time zone. Trip delay mapping names a selected watch and a verified itinerary item; preparation leaves reservations unchanged. Research claims keep their original wording and show source-backed review.

## 12. Open items

- The compact Home header is approved as a mockup and not built yet. Hold the orb to talk and the amber Home dot from the navigation mockup are not built.
- A "Leave now" travel estimate needs locations on calendar events and reminders.
- The iOS widget's Swift (`apps/mobile/ios/JarvisWidget/`) has not been compiled yet. See its README.
