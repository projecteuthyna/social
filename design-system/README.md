# Social Desk design system

The design system for **Social Desk**, the place Project Euthyna's social media work gets done: posting, listening, grading the feed, managing accounts and agents, and watching the system run. It is for our workplace tools, not for readers. It should feel calm, clear and well made, like a good instrument: nothing on a screen that isn't doing a job.

## At a glance

| | Decision |
|---|---|
| **Feel** | Quiet, cool, exact. Whitespace and type do the work; colour is rare and always means something. |
| **Type** | **IBM Plex Sans** for everything read or scanned. **IBM Plex Mono** for values. One family, no serif. |
| **Grounds** | Cool neutrals: a pale grey ground with white panels in light, graphite in dark. |
| **Colour** | One hue, **verdigris**, for what we act on and what went well. Amber, vermilion and blue appear only as statuses. |
| **Shape** | Soft corners (6 to 20px), hairlines, almost no shadow. |
| **Icons** | Phosphor, regular weight; the fill weight means "on". |
| **Themes** | Light and dark, equal citizens. |

## How it relates to the public site

The public site is a publication: warm parchment, Caslon, squared corners. Social Desk is the workshop behind it, and must never be mistaken for it.

- **Shared:** verdigris as the one brand hue (`accent`), IBM Plex Mono for values, plain sentence-case writing, no emoji in our own words, and no party colours.
- **Different:** cool grounds instead of parchment, a sans for all reading, rounded corners, a dark theme, and status colours an operations tool needs.
- Do not use the site's serif faces, parchment colours or components here. Do not use these tokens on the public site.

## Principles

1. **Reading comes first.** Most time here is spent reading posts and lists. Set what is read in `reading` or `body`, keep lines within `width-reading`, and give text room.
2. **One thing at a time is loud.** A screen has at most one `accent` fill. Everything else is text, hairlines and space.
3. **Colour is a signal.** If removing a colour loses no information, remove it.
4. **Flat by default.** Panels sit on the ground by tone. Only what floats (a menu, a dialog) casts a shadow.
5. **The same in light and dark.** Use tokens, never literal colours, so both themes come for free.

## Writing

Social Desk speaks like a colleague reporting the state of things. Short, factual, present tense.

- Say what happened and what happens next: `Sent 14:02.` · `Waiting. Goes out at 14:07.` · `Failed: Bluesky refused the image.`
- Sentence case everywhere, including labels and buttons. No all-capitals labels.
- Buttons are verbs that name the act: `Post`, `Withdraw`, `Add to follow list`. Never `OK` or `Submit`.
- Address the person as "you". The system is "Social Desk"; agents are named by their role.
- No exclamation marks, no apology theatre ("Oops"), no emoji in our own words. Emoji inside a post we display are content and stay as written.
- An empty state says what is true: `Nothing is waiting.` It does not sell a feature.

## Colour

**Grounds.** A screen is `bg-page`. A panel on it is `bg-surface`, set apart by tone, with a `line` hairline where tone is not enough. Wells such as inputs and quoted posts are `bg-sunken`. Menus and dialogs are `bg-raised` with a shadow. `bg-hover` marks what the pointer is on and nothing else.

**Text.** `text` for what matters, `text-secondary` for what supports it, `text-muted` for timestamps, counts and placeholders. All three hold 4.5:1 on every ground in both themes. Do not go lighter than `text-muted` for anything meant to be read.

**Verdigris.** `accent` fills the primary action of a screen and draws the focus ring. `accent-text` is for links. `accent-tint` marks what is selected. On an `accent` fill, text is `on-accent`: white in light, near-black in dark.

**Statuses.** Four, and each always appears with a word, never as colour alone.

| Status | Tokens | Means | Example |
|---|---|---|---|
| Positive | `positive-text`, `positive-tint` | Done and healthy | Sent, Online, Ready |
| Caution | `caution-text`, `caution-tint` | Not finished, not wrong | Waiting, Queued, Drawing |
| Critical | `critical-text`, `critical-tint` | Stopped; needs a person | Failed, Refused, Offline |
| Info | `info-text`, `info-tint` | A notice from the system | New version |

Positive is verdigris: there is no second green. Something with no status worth colouring (a draft, a withdrawn post) is `text-secondary` on `bg-sunken`.

**Never colour a party.** Posts and accounts from elected officials appear here. A party is written as a word or letter in `text-secondary`. `info-text` and `critical-text` are statuses of our system and are never used to mean Democrat or Republican.

**Focus.** Every focusable thing shows a solid 2px `accent` ring, offset 2px. It holds 3:1 on every ground in both themes.

## Type

Two faces, chosen by what the text is for.

- **IBM Plex Sans** (`font-sans`) is for everything read or scanned. Titles are semibold with slightly tight tracking; text is regular. Emphasis is weight 600, not colour and not italics.
- **IBM Plex Mono** (`font-mono`) is for values: a literal someone could look up, compare or copy. Handles, times, dates, counts, ids, URLs. Never for sentences or labels.

| Use | Style |
|---|---|
| The screen's name, once | `title-xl` |
| Sections and panels | `title-lg`, `title-md`, `title-sm` |
| A post's body, a draft, any text read in sequence | `reading` |
| Interface text | `body`, with `body-strong` for emphasis and buttons |
| Second lines, captions, help | `small` |
| Field, column and group names | `label` |
| Values | `value`, `value-sm`; `value-lg` for a figure that is the point of a panel |

Use at most three styles in one panel. The font files cover Latin and extended Latin. Posts in other scripts fall back to the system's fonts through the font stack; do not substitute a face for them.

## Space and shape

- **Spacing** is a 4px scale, `space-1` to `space-16`. Prefer more space to a line: separate rows with `space-4` of padding and a `line` hairline at most, sections with `space-8` and no rule.
- **Width.** Reading text stops at `width-reading`. A screen's content stops at `width-content`.
- **Corners** grow with the thing: `radius-sm` for chips, `radius-md` for controls, `radius-lg` for panels and images, `radius-xl` for dialogs, `radius-full` for avatars and dots. A thing inside another takes the smaller radius.
- **Lines** are 1px. `line` is decoration and may be dropped; `border-control` is the edge of a control and may not.
- **Shadows** mean "floating". `shadow-sm` is for a panel that needs lifting off the ground and is usually unnecessary; `shadow-md` for menus; `shadow-lg` for dialogs. Nothing flat has a shadow. No gradients, no blur for decoration.

## Motion

Quick and quiet: 120 to 200ms, ease-out, fades and moves of 8px or less. Nothing bounces, nothing loops. Honour `prefers-reduced-motion` by removing movement altogether.

## Icons

The icon set is **Phosphor** (MIT), in its regular weight: an even, rounded line that sits well beside IBM Plex Sans and the soft corners. It is a different set from the public site's, on purpose.

- **One glyph per meaning.** [icons/README.md](icons/README.md) lists which glyph stands for which meaning: reply, repost, like, withdraw, the statuses and the rest. Use that glyph, and add to the list before using a new one.
- **Words first.** A glyph supports a word; it rarely replaces one. A glyph without a visible word has an accessible name and a tooltip.
- **Sizes** are 16, 20 and 24px: 16 beside `small` and `label`, 20 beside `body`, 24 beside titles or alone.
- **Colour** is inherited from the text beside it. A glyph alone is `text-secondary`.
- **On and off.** "On" is Phosphor's fill weight in `accent-text`; "off" is the regular weight. A status glyph is the fill weight in its status colour, beside its word. No other weights.
- Glyphs are inline SVG with `fill="currentColor"`, from `@phosphor-icons/core` 2.1.1. No icon font, no emoji as icons, no brand logos: a platform is named in words.

## Building with it

The system defines foundations only: colour, type, space, shape, depth and icons. It has no components. Build what a screen needs from these tokens, and do not borrow components from the public site's system.

## What is in this folder

| Path | What |
|---|---|
| `tokens.json` | The tokens: colour in both themes, the type scale and fonts, spacing, radius, shadow, widths. The source for everything else here. |
| `tokens.css` | The same tokens as CSS custom properties, a class for each type style, and the `@font-face` rules. Generated from `tokens.json` by `build.py`; do not edit it by hand. |
| `fonts/` | IBM Plex Sans and IBM Plex Mono as woff2, with their licences (SIL Open Font License). |
| `icons/` | The Phosphor glyphs the system uses, the meaning each stands for, and the licence (MIT). |
| `specimen.html` | The foundations applied to made-up content. Open it in a browser to see the system in each theme. |

To change a value, edit `tokens.json` and run `python3 design-system/build.py`. Then look at `specimen.html` in both themes.

A page takes the light theme, or the dark one where the system asks for dark. Setting `data-theme="light"` or `data-theme="dark"` on the root element fixes the theme whatever the system says.
