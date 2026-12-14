# Icons

The icon set is Phosphor, in its regular weight, with one glyph for each meaning. Use the glyph this table names for a meaning, and add a row here before using a glyph it does not list.

| Group | Meaning and glyph |
|---|---|
| Acting on a post | Reply `chat-circle`, Repost `repeat`, Quote `quotes`, Like `heart`, Follow `user-plus`, Post `paper-plane-tilt`, Withdraw `arrow-counter-clockwise`, Edit `pencil-simple`, Copy `copy`, Keep `bookmark-simple`, Open elsewhere `arrow-square-out` |
| Grading the feed | More like this `thumbs-up`, Less like this `thumbs-down`, Hide `eye-slash`, Show `eye` |
| Subjects | Feed `rss`, Outbox `tray-arrow-up`, Account `user-circle`, Follow list `users`, Agent `robot`, Reporting `chart-line-up`, Story `newspaper`, Notices `bell`, Settings `gear` |
| In content | Image `image`, Link `link-simple`, Mention `at`, Date `calendar-blank` |
| Status | Done `check-circle`, Waiting `clock`, Needs attention `warning`, Failed `x-circle`, Notice `info` |
| Interface | Search `magnifying-glass`, Filter `funnel`, Adjust `sliders-horizontal`, Add `plus`, Close `x`, More `dots-three`, Back `arrow-left`, Open `caret-right`, Expand `caret-down`, Light theme `sun`, Dark theme `moon` |

**The files.** The glyphs in the table are in this folder, unchanged from `@phosphor-icons/core` 2.1.1 (MIT, see `LICENSE.txt`): `regular/<name>.svg`, and `fill/<name>-fill.svg` for the fill weight. Put a glyph in the page as inline SVG. Keep the 256 viewBox and `fill="currentColor"`; set only width and height. No icon font and no runtime icon library. A glyph not listed is copied in from the same package and version when its row is added.

**Rules.**
- Sizes are 16, 20 and 24px: 16 beside `small` and `label`, 20 beside `body`, 24 beside titles and where the glyph stands alone.
- A glyph takes the colour of the text beside it. A glyph alone is `text-secondary`, and `text` under the pointer.
- "On" is the fill weight in `accent-text`: a post we liked, a filter that is applied. "Off" is the regular weight. No other weights are used.
- A status glyph is the fill weight in its status colour, and still stands beside its word.
- A glyph without a visible word has an accessible name and a tooltip saying what it does.
- Phosphor's brand logos are not used. A platform is named in words.
