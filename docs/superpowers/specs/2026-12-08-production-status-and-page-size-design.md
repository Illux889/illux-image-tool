# Production status, page size and enlargement: design

Date: 2026-12-08. Builds on v0.3.1 plus the network temp folder fix (branch `fix/network-temp-folder`, 0.3.2).

## 1. Why

Illux runs every order through Automation Engine (AE). After the tool has prepared a file, AE must decide where it
goes next, without a person looking at it:

- straight to production, because the file was already right and the tool did not have to touch it;
- to production, but known to have been corrected by the tool;
- to the error route, where another script (not part of this work) sends a webhook to Monday.

Orders also carry the ordered width and height (from the order XML, put into the AE workflow parameters by Illux).
The PDF must have exactly that size, and some products must come out 1 mm bigger on every side.

## 2. What the user asked for (their decisions)

1. **A status value per file that AE can read and route on**, written to a small **result XML file** next to the
   output. Three values: `READY`, `FIXED`, `FAILED`. Illux reads it with an XML SmartName and routes on it.
   The result file is for AE routing; Illux passes information on to support itself.
2. **Size check**: the ordered width and height (mm) arrive as Script Parameters. If the PDF is not that size,
   **scale it to the ordered size** (and the file is then `FIXED`).
3. **Enlargement**: on a route that asks for it, **everything on the page is scaled** so the page is 1 mm bigger on
   every side: ordered 200 × 250 mm gives a 202 × 252 mm PDF. No new image content is made for the extra area.
4. **Pages are never rotated.**
5. **Image files go through the same way**: they are converted to PDF with as little change as possible, then get
   everything a PDF gets. **The output is always PDF.**
6. **Colour profiles are never touched.** An image converted to PDF keeps exactly the profile it had.
7. Illux sets up the AE routes; there are separate tickets for "with enlargement" and "without".

## 3. Goals, non-goals, anti-goals

Goals
- One status per file, reliable enough to send `READY` files to production unattended.
- Every output PDF has the ordered size (plus the enlargement when asked).
- One run of the tool does everything for a file; one status comes out of it.

Non-goals
- Rotating pages, or deciding that a turned page "is the same size".
- Making bleed content (mirroring or stretching edge pixels). The whole page is scaled instead.
- Colour conversion or changing, adding or removing ICC profiles.
- Changes to the watched folders (they keep working as they do; this is for the AE command).
- The Monday webhook script.

Anti-goals (a failure even if it "works")
- A `READY` file that the tool changed, or that has anything doubtful about it.
- Visibly distorted output (squashed text, oval circles).
- Any colour change.
- A partial or wrong PDF passed on for a `FAILED` file.
- Existing AE tickets behaving differently: without the new parameters, everything stays exactly as in 0.3.x.

## 4. Constraints

- AE's Run Script task knows only exit codes 0/1/2 (OK/Warning/Error); everything else must travel as files in the
  output folder AE gives (`%2`). AE continues the workflow with the files written there.
- Script Parameters arrive one per line through the wrappers. **The batch wrapper splits `name=value` at the `=`**
  and only joins it again for parameters it knows (`output`, `quality`, `filter`, `missingppi`); the new parameters
  must be added there (`IlluxImageTool.bat`). The PowerShell wrapper passes them through unchanged.
- The tool runs on a Windows Script Runner machine and writes to AE folders on a file server (UNC paths).
- Existing guarantees stay: ICC profiles and colours never change; JPEG data is not re-encoded unless pixels change;
  unchanged PDF objects are copied byte for byte (PdfRewriter); a failed file writes no output.
- Known limits stay: Lab images cannot be written to PDF (Error); encrypted, signed and Illustrator PDFs are refused.

## 5. Approaches

1. **Extend the existing tool (chosen).** It already reads and rewrites PDFs and writes images to PDF. Size check,
   scaling and the result file are added to the same run, so each file is read once and gets one status.
2. A second, separate script for size and enlargement. Rejected: the file is processed twice, the two runs can
   disagree about the status, and the ppi would be judged before the final size is known.
3. AE's own PDF tasks for scaling. Rejected: the user wants it in this tool, and the tool's status would not know
   about the scaling.

## 6. The design

### 6.1 New AE parameters

| Parameter | Meaning |
|---|---|
| `width=<mm>` | Ordered width in mm (`200`, `200.5`; the tool also takes `200,5`, but the batch wrapper cannot pass a comma, so the docs say: use a point, and the PowerShell script). |
| `height=<mm>` | Ordered height in mm. `width` and `height` come together; one without the other is an Error. |
| `enlarge=<mm>` | Make the page this much bigger on **every side** by scaling everything. Illux uses `enlarge=1`. Needs `width`/`height`. Allowed: more than 0, at most 10. |
| `result` | Write a result file per input (section 6.4). |

- Values must be positive numbers, at most the tool's largest page (the PDF writer's existing limit); anything else
  is an Error naming the parameter, like other bad parameters today.
- **When `width`/`height` are given, the output is always PDF** (`output=` is ignored, as it already is for PDF
  input). The result file is written whenever `result` is given; my call: `width`/`height` also switch it on, so a
  production ticket cannot forget it.
- Without any new parameter, nothing changes.

### 6.2 Order of the work for one file

1. **Image file in?** Convert it to a one-page PDF with the existing `PdfImageWriter` (JPEG copied as it is, other
   formats lossless, the image's own ICC profile embedded unchanged, page size = pixels ÷ ppi, the
   `missingppi` rule applies). This is "taking the image's place", not a fix: on its own it does not make the file
   `FIXED`. Lab images and other formats the writer refuses: `FAILED`.
2. **Size check and scaling** of every page (6.3).
3. **The existing image work** (8 bit, resample by the resolution rules, baseline) on the images in the PDF, judged at
   the size they are drawn at **after scaling to the ordered size, before the enlargement** (my call): the
   enlargement is a small allowance the user asked for and must not by itself cause a resample or a `FIXED`
   (it lowers the ppi by about 1 %).
4. Write the PDF (one rewrite pass for 2 and 3 together where possible) and the result file.

### 6.3 Size check, scaling and enlargement

- **Measured size of a page:** its TrimBox if it has one, else CropBox, else MediaBox; times `/UserUnit`; width and
  height **as displayed** (swapped for `/Rotate` 90/270). In mm (1 pt = 25.4/72 mm).
- **Right size:** both sides within **0.5 mm** of the ordered size. Then no size change.
- **Wrong size, same proportions:** if the measured and ordered proportions (width ÷ height) differ by **at most 1 %**,
  the page is scaled to the ordered size exactly: x and y each by their own factor (the difference is invisible at
  1 %). Status `FIXED`, change text e.g. `page 1: 199.0 × 248.1 mm → 200 × 250 mm`.
- **Wrong proportions** (more than 1 %, for example a turned 250 × 200 page for an order of 200 × 250): `FAILED`,
  note e.g. `page 1 is 250 × 200 mm, ordered 200 × 250 mm: proportions differ, not scaled`. Nothing is rotated.
- **Every page** is checked and handled on its own; if any page fails, the whole file fails.
- **Enlargement** (`enlarge=e`): after the size step, the page is scaled so its measured box becomes
  (ordered width + 2e) × (ordered height + 2e), again x and y each by their own factor. The ordered size check comes
  first, so a wrong-proportion page fails before any enlargement. Example: 200 × 250 ordered, `enlarge=1` → 202 × 252.
  Enlargement that was asked for **does not** make a file `FIXED`.
- **How the page is scaled:** the page's drawing is wrapped in one transformation (`q sx 0 0 sy tx ty cm … Q`) and
  every page box (MediaBox, CropBox, BleedBox, TrimBox, ArtBox) is scaled by the same transformation, so the page
  stays the same apart from its size: nothing is cropped, nothing is added. Image pixels are not touched by this
  step. Annotation rectangles (links, form fields, comments) are moved with it.
- **The scaling is centred** on the middle of the measured box (my call, from "1 mm bigger on every side"): the
  enlarged page grows by the same amount on all four sides, and the ordered area stays in the middle.
  The written PDF page then keeps its MediaBox corner where it was (usually `0 0`): boxes and drawing move together,
  so it looks the same, but Illustrator opened a page whose corner moved to a negative, fractional place (e.g.
  `-2.86 -2.84`) with a white line along the top (2026-12-15).
- The two scalings (to the ordered size, then the enlargement) are combined into one transformation per page.
- **Image files with EXIF orientation 5–8** (phone photos turned by a tag): the size check uses the shape as
  displayed, which is the shape that prints (my call). A photo displayed the other way round from the order is a
  turned page: `FAILED`.

### 6.4 Result file

- One per input file, in the output folder, named after the input's base name: `<base name>.result.xml` (for
  `card.jpg` → `card.pdf` → `card.result.xml`). Written also when the file fails (then it is the only file written
  for that input). Written to a temporary name and renamed, like the outputs. AE always overwrites (no `(2)`
  suffixes). A job with several files gets one result file per file, each found by its own name (my call: Illux's
  orders are one PDF per job, so this is the normal case).
- UTF-8, small and flat, so one XML SmartName per value is enough:

```xml
<?xml version="1.0" encoding="utf-8"?>
<result>
  <status>FIXED</status>
  <input>313558_1_1_1stk.pdf</input>
  <output>313558_1_1_1stk.pdf</output>
  <changes>page 1: 199.0 × 248.1 mm → 200 × 250 mm; page 1, image 1: 72→75 ppi (…)</changes>
  <notes></notes>
  <ordered>200 × 250 mm</ordered>
  <size>202 × 252 mm</size>
</result>
```

- **Status rules:**
  - `FAILED`: the file's status is Error (it could not be read, refused, a page with wrong proportions, …).
    `<output>` is empty; `<notes>` has the reason.
  - `FIXED`: not failed, and the tool changed something that was asked to be right (size scaled to the order, 16→8
    bit, resampled, progressive→baseline, a JPEG re-encoded), **or** there is any warning (for example no ppi stored,
    upscale above 4×, inline images or images not drawn on a page that were not checked). Warnings go in `<notes>`.
  - `READY`: nothing of the above. Copying, converting an image to PDF and the requested enlargement do not count as
    changes.
- **An ICC profile that cannot be embedded** (it does not match the image's colour model, which today makes the PDF
  writer fall back to a device colour space) is `FAILED`: that would be a colour change (my call, from "never touch
  the profile").
- **Task exit code** stays as today (worst of OK/Warning/Error per file), so the existing Error route keeps working:
  `FAILED` is Error; `FIXED` is OK, or Warning when it has a warning; `READY` is OK. The result file is the routing
  signal. The task log keeps its one line per file and also shows the status, e.g. `card.pdf: FIXED: …`.

### 6.5 What stays the same

- All of section 4's guarantees, the resolution rules, the watched folders and every existing parameter.

## 7. Left to the builder

- How the page scaling is fitted into PdfRewriter (new page dictionary objects and a wrapping content stream, or an
  extra content stream before and after the existing ones), and how much of 6.2 step 2 and 3 share one rewrite.
- How `Changed` is tracked per step so `READY`/`FIXED` follow 6.4.
- XML writing details (escaping, number format with a decimal point).
- Tests: the user's own cases first (200 × 250 right size → `READY`; 199 × 248 → scaled, `FIXED`; turned → `FAILED`;
  `enlarge=1` → 202 × 252 and still `READY`; a JPEG with an ICC profile → PDF with the same profile bytes, `READY`).

## 8. Known effects to keep in mind

- Scaling a page **to the ordered size** changes the ppi of its images; that can cause a resample (and the file is
  `FIXED` anyway because it was scaled). The enlargement does not count (6.2 step 3).
- The resolution rules are whatever is set in Settings on the Script Runner machine (on 2026-12-08: one rule, target
  75, leave alone 75–2400).
