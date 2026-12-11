# Wallpaper cut in one step: design

Date: 2026-12-11. Builds on v0.4.0 (production status, ordered page size, enlargement; design
`2026-12-08-production-status-and-page-size-design.md`, called "the 0.4.0 design" below).

## 1. Why

Illux sells wallpaper (Danish: *tapet*) from a library of artwork. The customer picks a motif, the size of the
artwork before cutting, and how much to cut off each side, so they get exactly the part they saw in the shop. The
order then carries:

| Value (Monday / AE workflow parameter) | Example (order 356244) |
|---|---|
| Width before cutting (*Bredde før beskæring*) | 330 cm |
| Height before cutting (*Højde før beskæring*) | 171.05 cm |
| Cut from the left (*Beskæring fra venstre*) | 17.35 cm |
| Cut from the top (*Beskæring fra top*) | 8.3 cm |
| Ordered width and height (`bredde`, `højde`) | 300 × 155.4 cm |

The cut from the right and the bottom follows: 330 − 17.35 − 300 = 12.65 cm and 171.05 − 8.3 − 155.4 = 7.35 cm.
An SVG made with the order (`P_356244_1-p1.svg`) shows the customer the cut as a dashed rectangle on the artwork.

Today AE does this in two tasks:

1. **Skaler** (classic technology): resize the page to `width before cutting × 10` × `height before cutting × 10` mm,
   *Scale to Fit (Disproportional)*, page box *Media Box*.
2. **Optimize PDF → Page Boxes**: MediaBox enlarged by 2 mm; TrimBox = ordered size + 2 mm, placed at
   H offset `cut left × 10` mm and V offset `−cut top × 10` mm; then MediaBox = TrimBox.

For order 356244 this gave a 3002 × 1556 mm PDF whose left edge sits exactly 173.5 mm into the scaled artwork: all
2 mm of the extra width ended up on the right, none on the left.

Problems with this: the original is not always a PDF (it can be a JPG, TIFF, …, in any size), the two tasks plus
their SmartName sums (`*10`) are easy to get wrong, the extra 2 mm is not even, and nothing tells the workflow
whether the result is sound.

## 2. What the user asked for (their decisions)

1. **The whole chain in one step**, in the tool, through the Run Script parameters: any original (PDF or image)
   in, the finished wallpaper PDF out.
2. The steps: turn an image into a PDF; scale the whole artwork to the size before cutting (stretching slightly is
   fine); cut out the ordered area at the customer's cut values; then make it **1 mm bigger on every side by
   scaling**, exactly like `enlarge=1` does today. 1 mm on **each** side, evenly.
3. **Cut like AE does today** (approach A below): the cut is made with the page size; what is cut away is no longer
   printed or shown but stays inside the file.
4. **The four new parameters switch the wallpaper cut on.** Without them, everything works exactly as now.
5. **`unit=cm`** may be given so the cm values from Monday go in directly, without `*10` sums. **`enlarge` is always
   millimetres**, whatever `unit` says.
6. **A wallpaper is always `FIXED`** when it goes through, because the tool always changes it (scaled and cut).
   Never `READY`.
7. **Wrong proportions still fail.** A `FAILED` file still makes the Run Script task end with Error (decided on
   2026-12-10: the user does not want that changed).
8. Everything else works as it does now.
9. **The whole page is the artwork**, like AE's Skaler today: a print file with a bleed border around its motif has
   the border stretched with it. Illux will remove such borders from the print files by hand.

## 3. Goals, non-goals, anti-goals

Goals
- One Run Script task turns any supported original into the finished wallpaper PDF: ordered size plus 1 mm on every
  side, showing exactly the part the customer chose.
- One status per file (`FIXED` or `FAILED`), routed as in 0.4.0.

Non-goals
- Removing the cut-away parts from the file (approach B).
- Reading the order XML or Monday directly; the values keep arriving as Script Parameters.
- Changing the watched folders, the resolution rules or any existing parameter.
- Cuts from the right and bottom as parameters (they follow from the other values).

Anti-goals (a failure even if it "works")
- A wallpaper that shows a different part of the artwork than the customer saw (cut shifted, mirrored, rotated).
- An uneven extra margin, or a white strip at an edge where the artwork should be.
- Visibly distorted artwork (more than the 1 % proportion allowance).
- Any change to existing tickets that do not use the new parameters.

## 4. Constraints

- All of the 0.4.0 design's constraints (section 4 there): exit codes 0/1/2, the output folder from `%2`, UNC paths.
- **The batch wrapper `scripts/ae/IlluxImageTool.bat` splits `name=value` at the `=`** and joins it again only for
  the names it knows. `fullwidth`, `fullheight`, `cutleft`, `cuttop` and `unit` must be added to its `join_value`
  list. The PowerShell wrapper passes them through unchanged.
- The batch wrapper cannot pass a decimal comma; values like `17.35` need a decimal point (already true for
  `width`/`height`, see the AE guide). The tool also accepts `17,35` (from the PowerShell wrapper).
- Wallpapers are large: 3–4 m wide is normal. The tool's largest page (`MaxPageMm`, 15,000 mm) applies to every size
  parameter.

## 5. Approaches

**A. Cut with the page size, as AE does today (chosen).** The page's drawing is scaled and moved with one
transformation and the page boxes are set to the cut area. Everything outside the page is no longer printed or shown
but stays in the file. Vector stays vector, nothing is recompressed, and it reuses the page scaling the tool already
has (0.4.0: the page drawn as one Form XObject under a `cm`). Files stay as big as the original.

**B. Also remove what is cut away.** As A, but images (and image files) are cropped to the cut area. Smaller files,
nothing hidden left behind, but every JPEG would be decoded and saved again (with loss) and it is clearly more work.
Not chosen: the print is identical, and A matches what production gets from AE today.

(Not considered further: taking the extra 1 mm from the artwork around the cut instead of scaling. The user chose
scaling, which also works when a side is not cut at all.)

## 6. The design

### 6.1 New AE parameters

| Parameter | Meaning |
|---|---|
| `fullwidth=<size>` | Width of the artwork before cutting. |
| `fullheight=<size>` | Height of the artwork before cutting. |
| `cutleft=<size>` | How much is cut off on the left. `0` allowed. |
| `cuttop=<size>` | How much is cut off at the top. `0` allowed. |
| `unit=mm` / `unit=cm` | The unit of `width`, `height`, `fullwidth`, `fullheight`, `cutleft` and `cuttop`. Default `mm`. **Not** `enlarge`, which is always mm. |

- **The four cut parameters come together, and they need `width` and `height`** (the ordered size = the part that is
  kept). One to three of them, or any of them without `width`/`height`: Error naming what is missing, like
  `width` without `height` today. No file is processed.
- Values: numbers with a decimal point or comma; `fullwidth`/`fullheight` above 0, `cutleft`/`cuttop` from 0; after
  converting to mm, at most the tool's largest page. Anything else is an Error naming the parameter.
- `unit` takes `mm` or `cm` (any case); anything else is an Error. `unit` also works for plain `width`/`height`
  tickets without a cut. Limits are checked after conversion (so `width=1600 unit=cm` is too big).
- Like `width`/`height` today, the cut parameters switch on the result file and make the output always PDF.
- `enlarge` keeps its meaning and limits (mm, 0 to 10). Illux uses `enlarge=1`.

Example ticket for order 356244 (values straight from the workflow parameters, in cm):

```
width=[bredde]
height=[højde]
fullwidth=[width before cutting]
fullheight=[height before cutting]
cutleft=[cut from the left]
cuttop=[cut from the top]
unit=cm
enlarge=1
result
```

plus the operations the ticket wants (`8bit`, `resample`, `baseline`), which work as always.

### 6.2 Order of the work for one file

As in the 0.4.0 design 6.2, with the size step replaced:

1. **Image file in?** Convert it to a one-page PDF exactly as in 0.4.0 (JPEG copied as it is, other formats lossless,
   the ICC profile unchanged; page size = pixels ÷ ppi; `missingppi` applies; Lab images and profiles that cannot go
   in unchanged: `FAILED`).
2. **The cut** of every page (6.3).
3. **The existing image work** (8 bit, resample by the resolution rules, baseline) on the images in the PDF, judged at
   the size they are drawn at **after scaling to the size before cutting, before the enlargement** (the size they
   print at; same idea as 0.4.0). An image that is partly or wholly cut away is still processed whole (approach A).
4. Write the PDF and the result file, as in 0.4.0.

### 6.3 The cut

All sizes in mm (after `unit`). For each page:

- **Measured box: the MediaBox** (the whole page), like AE's Skaler today, **not** 0.4.0's TrimBox-first rule;
  times `/UserUnit`; width and height **as displayed** (swapped for `/Rotate` 90/270). User decision (2026-12-11):
  two library PDFs (`Regndråber - 177_250cm.pdf`, `Tøthed.pdf`) have 1 cm of bleed around a 177 × 250 cm TrimBox;
  the bleed is stretched with the artwork, as AE does today, and Illux will remove such borders from the print files
  by hand over time. Plain `width`/`height` tickets keep 0.4.0's TrimBox-first rule.
- **Check the numbers fit:** `cutleft + width ≤ fullwidth` and `cuttop + height ≤ fullheight`. Up to **0.5 mm** over
  (rounding in the order values; the shop's SVG shows 7.34 where the sum gives 7.35) is accepted (my call): the kept
  area is first moved in by that amount; if it still sticks out (the cut on that side is already 0, so `width` itself
  is up to 0.5 mm more than `fullwidth`), it is trimmed to the artwork's edge and the enlargement step stretches it to
  the full final size, so no blank strip appears. More than 0.5 mm over: `FAILED`, details e.g.
  `cut does not fit: cut left 173.5 mm + width 3000 mm is more than the width before cutting 3150 mm`. This check
  depends only on the parameters, but it is done per file so a result file is written and the file can be routed
  (my call; the user was told a cut that does not fit is `FAILED`).
- **Proportions:** compare the measured box with `fullwidth × fullheight`, using the 0.4.0 proportion rule:
  proportions within 1 % → the artwork is **always** scaled to exactly `fullwidth × fullheight`, x and y each by their
  own factor, also when it is already within 0.5 mm (my call: the cut values are measured on exactly that size, and a
  wallpaper is `FIXED` anyway, so there is no "leave alone" case); more than 1 % → `FAILED` (`page 1 is 4442.0 × 3000.0 mm, before cutting 3300 × 1710.5 mm: proportions
  differ, not scaled`). Pages are never rotated.
- **Placement:** the scaled artwork's displayed top-left corner is the origin of the cut values: the kept area starts
  `cutleft` from the displayed left edge and `cuttop` from the displayed top edge, and is `width × height`. For a page
  with `/Rotate`, "left" and "top" are as displayed (the transformation maps them to page space, like 0.4.0 maps the
  size).
- **Enlargement:** the kept area is then scaled about its own centre to `(width + 2·enlarge) × (height + 2·enlarge)`,
  x and y each by their own factor, exactly like 0.4.0's enlargement. For order 356244: 3000 × 1554 mm → 3002 × 1556
  mm, 1 mm extra on every side.
- **One transformation per page:** stretch to the size before cutting, move the kept area to the page origin, and the
  enlargement, combined into one `cm` (as 0.4.0 combines its two scalings). The page's original drawing stays one
  Form XObject (0.4.0 fix wave F1), so patterns and shadings scale with it.
- **Page boxes:** MediaBox, CropBox, TrimBox and BleedBox of the output page are all the final page
  (`0 0 W H` for the enlarged kept area); an ArtBox is removed (my call: it describes artwork that may now lie partly
  outside the page). This matches AE's result today (MediaBox = TrimBox = BleedBox).
- **Annotations** (links, comments): their rectangles are moved with the transformation, as in 0.4.0; those that end
  up outside the page stay in the file, outside the page.
- **Every page** gets the same cut (my call; wallpapers are one page). If any page fails, the file fails.

### 6.4 Status and result file

- As the 0.4.0 design 6.4, with one change: **a wallpaper that does not fail is always `FIXED`** (user decision 6),
  even when the artwork already had exactly the size before cutting.
- `<details>` names the cut, e.g.
  `page 1: 4442.0 × 2302.0 mm → 3300 × 1710.5 mm, cut 173.5 mm left and 83 mm top to 3000 × 1554 mm`, followed by any
  other changes and warnings, as today.
- `<ordered>` is the ordered size (`3000 × 1554 mm`), `<size>` the final size (`3002 × 1556 mm`). Sizes in the log
  and the result file are always mm, also with `unit=cm` (my call: one unit in every message).
- Exit codes unchanged: `FAILED` → Error; `FIXED` → OK, or Warning when there is a warning.

### 6.5 What stays the same

- Every ticket without `fullwidth`, `fullheight`, `cutleft`, `cuttop` and `unit` behaves exactly as in 0.4.0: the
  same output, messages, statuses and exit codes.
- Refusals stay: `.ai` files, PDFs with Illustrator editing data (`AIPrivateData`), encrypted and signed PDFs.
  (The library's Illustrator PDFs without editing data, like `Verdenskort tapet sort-hvid.pdf`, are accepted today.)
- The resolution rules, the watched folders, the Settings app and the updater.

### 6.6 Documentation and release

- `--help` (`CliHelp.cs`), the AE guide (`docs/ae-setup.md`: a "Wallpaper" part under "Production status" with the
  example ticket above), the README parameter list, and release notes `docs/release-notes/v0.5.0.md`. 0.5.0 because
  it is a new feature.

## 7. Left to the builder

- Whether the cut is a new mode of `PageSizing.Plan` or a planner of its own, and how `PageSize` carries the cut.
- How the box placement and the ArtBox removal fit into `PdfPageScaler`.
- Image files: today `ImageToPagePdf` writes an image straight at the final size (`PdfImageWriter.WriteAtSize`) and
  never goes through `PdfPageScaler`, so it cannot place an image larger than the page at an offset. Either convert
  the image at its own size (pixels ÷ ppi) and send that PDF through the same cut as a PDF original, or teach the
  writer to draw at an offset. The result must be the same as for a PDF of the same artwork.
- Number formatting and parsing details (reuse `ParseMillimetres`).
- Tests, the user's own case first: order 356244 with the real numbers (artwork 4442.0 × 2302.0 mm, before cutting
  330 × 171.05 cm, cut 17.35 left and 8.3 top, ordered 300 × 155.4 cm, `unit=cm`, `enlarge=1`) → 3002 × 1556 mm,
  `FIXED`. Because the 1 mm comes from scaling the kept area (6.3), the page's left edge shows the artwork exactly
  173.5 mm in from the artwork's left edge and the top edge exactly 83 mm down from its top; in page space the scaled
  artwork's left edge lies at −173.5 × 3002/3000 ≈ −173.616 mm. Then: a JPEG original; `cutleft=0 cuttop=0`; a cut that does not fit (by 0.3 mm → moved
  in; by 2 mm → `FAILED`); wrong proportions → `FAILED`; a page with `/Rotate 90`; parameters missing → Error;
  `unit=cm` without a cut; the batch wrapper passing the new parameters.

## 8. Known effects to keep in mind

- The file is as big as the original: the cut-away artwork stays inside (approach A).
- The wallpaper library (`\\Server-01\produkter\TAPETER\Udvalgte tapeter\printfiler`, checked 2026-12-11) holds 163
  JPG, 60 TIFF, 51 PDF, 3 BMP and 2 PNG files, which the tool takes, but also 7 `.ai`, 7 `.eps`, 5 `.psd` and 1
  `.psb`, which it refuses (`FAILED`), as it does today. Supporting those is not part of this work.
- Images are judged at the size they print at before the enlargement, so the 1 mm does not cause a resample. Images
  are processed whole, including parts that are cut away.
- With the resolution rules set on the Script Runner (on 2026-12-08: one rule, target 75, leave alone 75–2400), a
  large wallpaper image below 75 ppi is upsampled whole, which can make big files.
