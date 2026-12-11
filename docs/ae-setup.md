# Using Illux Image Tool in Automation Engine

Illux Image Tool runs from a **Run Script** task. It converts images to 8 bit, resamples them to the ppi of the resolution rules (see below), makes JPEGs baseline, and can write a PDF.

It also takes **PDF files** (for example from CHILI Publish). Every image in the PDF gets the same treatment as an image file. A PDF in always gives **one PDF out**, with the same name, whatever `output=` says. The pages, page sizes and everything else in the PDF stay the same; only the pixels of the images change, and each image is still drawn at the same size.

## Set up (once)

1. **Install the tool on the machine that runs the scripts**, not on the Automation Engine (AE) server. This is the Windows machine with the Esko Script Runner. Run `IlluxImageTool-Setup-<version>.exe` there.
2. **Install the Esko Script Runner** on that machine, if it is not there yet.
3. **Register the Script Runner in Pilot:** Tools > Configure > Scripts. Add the machine name and port `1983`.
4. **Copy one script** into the Script Runner folder. The installer puts the scripts in `%ProgramFiles%\Illux Image Tool\scripts\ae`:
   - `IlluxImageTool.ps1` into `C:\Esko\bg_data_fastserverscrrunnt_v100\Scripts\PowerShell`
   - or `IlluxImageTool.bat` into `C:\Esko\bg_data_fastserverscrrunnt_v100\Scripts\BatchFile`

   You only need one of them. PowerShell is the better choice: Esko says it reports errors more reliably than a batch file.

   If these Script Runner folders already exist when you install, the installer offers to copy both scripts there for you ("Copy the Automation Engine scripts into the Esko Script Runner folders"). Those copies are replaced on every upgrade and removed when the tool is uninstalled, so do not edit them there; keep your own changes in a copy with another name.

   If the PowerShell script is blocked, the execution policy of the Script Runner machine must allow local scripts (for example `RemoteSigned`).
5. **Set up the Run Script task** in your ticket:

   | Field | Value |
   |---|---|
   | Run on | The Script Runner machine from step 3 |
   | Script Type | `PowerShell Script` (or `Batch File`) |
   | Script File | `IlluxImageTool.ps1` (or `IlluxImageTool.bat`) |
   | Transfer input file(s) to the Script Runner | Tick it if the Script Runner cannot reach the AE files directly |
   | Script Parameters | Click **Add** once for each parameter, one per line (see below) |

   AE adds the input files and the output folder by itself. You only add the parameters.

## Watched folders on a network share

The tool can also watch folders without Automation Engine (see the README). Its watcher service runs as Local System. For folders on a network share, choose another account with **Change account...** in the settings window. That account must be a **local Administrator** of the machine (or a managed service account in the local Administrators group), or the service cannot install updates.

## Parameters

Write each parameter on its own line. They are not case sensitive.

| Parameter | What it does |
|---|---|
| `8bit` | Reduce to 8 bits per channel if the image is deeper. |
| `resample` | Resample (up or down) to the target ppi of the matching resolution rule, if the ppi is outside that rule's range. `upsample` means the same. |
| `baseline` | Rewrite progressive JPEGs as baseline JPEGs. |
| `output=same` | Same format as the input. This is the default. |
| `output=pdf` | Write a PDF 1.6 with one page instead. |
| `output=both` | Write the image and the PDF. |
| `missingppi=72` | No resolution in the image: assume 72 ppi and give a warning. Default. |
| `missingppi=skip` | No resolution in the image: do not resample it and give a warning. |
| `missingppi=error` | No resolution in the image: treat it as an error. |
| `quality=95` | JPEG quality (1-100) when a JPEG has to be re-encoded. Default 95. |
| `filter=bicubic` | Resampling method, up and down. Also `lanczos` and `mitchell`. Default `bicubic` (Photoshop's plain Bicubic). |
| `width=200` | Ordered width in mm (or cm with `unit=cm`). Use a decimal point (`200.5`). Comes together with `height`; see "Production status" below. |
| `height=250` | Ordered height in mm (or cm with `unit=cm`). |
| `enlarge=1` | Make the page this much bigger (in mm) on every side, at most 10. Needs `width` and `height`. `enlarge=0`, or no `enlarge` at all, means no enlargement. |
| `fullwidth=330` | Wallpaper: width of the artwork before cutting. Comes together with `fullheight`, `cutleft` and `cuttop`; see "Wallpaper" below. |
| `fullheight=171.05` | Wallpaper: height of the artwork before cutting. |
| `cutleft=17.35` | Wallpaper: how much is cut off on the left. `0` is allowed. |
| `cuttop=8.3` | Wallpaper: how much is cut off at the top. `0` is allowed. |
| `unit=cm` | The unit of `width`, `height`, `fullwidth`, `fullheight`, `cutleft` and `cuttop`: `mm` (default) or `cm`. Not `enlarge`, which is always mm. |
| `result` | Write a result file with the status for each input file. `width`, `height` and the wallpaper parameters (`fullwidth`, `fullheight`, `cutleft`, `cuttop`) switch it on too. |

A PDF input ignores `output=`: it always gives one PDF.

`8bit`, `resample` and `baseline` are the operations.

- Give none of them: all three run.
- Give one or more: only those run.
- The other parameters never switch an operation on or off. A ticket with only `output=pdf` still runs all three operations and then writes a PDF.
- An unknown parameter is an error.
- The ppi is not set in the ticket. `resample=300` (or `upsample=300`, which v0.1 accepted) is an error: "ppi is set in Illux Image Tool Settings (Resolution rules), not in the AE ticket".

## Resolution rules

The ppi comes from **Settings → Resolution rules**, the same for Automation Engine and the watched folders. Changes apply to the next run; nothing needs restarting.

The print size of an image in cm is pixels ÷ ppi × 2.54 (per side). The rules are checked from top to bottom and the first rule the print size fits is used. If the image's ppi is inside that rule's "leave alone" range it is not resampled; otherwise it is resampled to the rule's target ppi and keeps its print size. Width and height are checked separately: only a side outside the range is resampled.

Defaults:

| Rule | Applies to | Target | Left alone at |
|---|---|---|---|
| Small | Fits within 40 × 30 cm (either way round) | 300 ppi | 250–350 ppi |
| Large | All other images | 200 ppi | 150–250 ppi |

The task log names the rule, for example `300→200 ppi (rule "Large": 62.3 × 41.6 cm; 7360×4912 → 4907×3275, bicubic)`.

If the rules in `config.json` are not valid, the tool uses the defaults above and the task ends with a Warning that says so.

## PDF files

An image inside a PDF has no ppi of its own. Its print size is the size it is drawn at on the page, and its ppi is its pixels ÷ that size. The rules above then decide, as for an image file. Each message names the page and the image, for example `card.pdf: page 1, image 1: 120→200 ppi (rule "Large": 61.0 × 45.7 cm; 2882×2159 → 4803×3598, bicubic)`.

- If no image needs a change, the PDF is copied unchanged (`no change needed`).
- If any image fails, the whole PDF fails and nothing is written for it.
- Encrypted or signed PDFs, and Illustrator files (`.ai`), are not supported (Error).
- A PDF without images is copied with the Warning `no images found`. Small images written straight into the page (inline images) are not processed: Warning `N inline image(s) not processed`.
- Images that are not drawn on a page (for example only in a comment or stamp, or in a fill pattern) are not processed: Warning `N image(s) not drawn on a page were not processed`.
- An image used at different sizes is processed once, for its largest width and its largest height, with a Warning.

### Known limits

- Images that are not drawn on a page are not processed. They get the Warning above.
- Encrypted PDFs, signed PDFs (a signature, not an empty signature field) and Illustrator files (`.ai`, or a PDF saved with Illustrator editing data) are refused.
- A few unusual PDF constructs are refused with `the PDF could not be read (…)` rather than risk changing them: non-ASCII names, or strings with carriage returns, inside compressed object streams, and slightly broken cross-reference tables.
- Such a file can be saved again from Acrobat and dropped in again.

## Production status

For tickets that must route a file without a person looking at it, the tool can tell AE what became of each file: `READY`, `FIXED` or `FAILED`. It writes that into a small **result file**. Nothing in this section applies, and nothing changes, unless the ticket has `width`, `height`, `enlarge`, `result` or one of the wallpaper parameters (`fullwidth`, `fullheight`, `cutleft`, `cuttop`). `unit` only sets the unit of the sizes; on its own it does nothing.

### The size of the order

Give the ordered size in mm (or cm with `unit=cm`) with `width=` and `height=` (both, or neither). **Use a decimal point** (`200.5`): the batch file cannot pass a decimal comma, so for sizes like that use the PowerShell script. The tool then:

- measures every page (its TrimBox if it has one, else the CropBox, else the MediaBox) and compares it with the order;
- leaves the page alone when both sides are within **0.5 mm** of the ordered size;
- scales the page to the ordered size when it is a different size but the proportions (width ÷ height) differ by **at most 1 %**. The file is then `FIXED`, for example `page 1: 199.0 × 248.1 mm → 200 × 250 mm`;
- gives `FAILED` when the proportions differ by more than 1 %, for example a page turned the wrong way round (250 × 200 mm for an order of 200 × 250 mm). **Pages are never rotated.**

Every page is checked. If one page fails, the whole file fails. A PDF with a rotated page is judged by the way it is displayed.

The output is **always a PDF** when `width` and `height` are given (`output=` is ignored). An **image file** becomes a one-page PDF of the ordered size; its colour profile is kept exactly as it was, and turning it into a PDF does not by itself make it `FIXED`. An image that cannot be put into a PDF with its profile unchanged (for example a Lab image, or a profile that does not match the image) gives `FAILED`. Colours are never changed.

The ppi of the images is judged at the ordered size, so the usual resolution rules still apply (see above).

### Enlargement

`enlarge=1` makes the page 1 mm bigger on **every side**, by scaling everything on it, so nothing is cropped and nothing is added. Ordered 200 × 250 mm becomes a PDF of 202 × 252 mm, with the ordered area in the middle. The size is checked and fixed first, so a page with the wrong proportions still fails. The enlargement does not by itself make a file `FIXED`. Without `enlarge`, or with `enlarge=0`, the page is not enlarged, so one ticket can pass `enlarge=1` or `enlarge=0` from a workflow parameter. The rectangles of links and comments on the page move with it (shapes drawn inside them, such as a highlight or ink, may not).

### Wallpaper

For wallpaper, one step does what two AE tasks did before (scale, then set the page boxes). The customer chooses the size of the artwork before cutting and how much is cut off the left and the top. The tool then:

1. makes a one-page PDF of an image file, if the original is an image (JPG, TIFF, ...);
2. scales the **whole page** to the size before cutting (`fullwidth` × `fullheight`);
3. cuts out the ordered area (`width` × `height`), starting `cutleft` from the left and `cuttop` from the top;
4. makes it bigger on every side with `enlarge`, as above.

The whole page (its MediaBox) counts as the artwork, like the Skaler task in AE. A bleed border around the motif is stretched with it. Plain `width` and `height` tickets still measure the TrimBox first.

The four values `fullwidth`, `fullheight`, `cutleft` and `cuttop` come **together**, and they need `width` and `height` (the part that is kept). Anything missing is an Error, and no file is processed. Use a decimal point (`17.35`), as for `width`. Add `unit=cm` to give the sizes in cm, so the values from Monday go in without a `*10` sum. `enlarge` stays in mm.

Example ticket for order 356244 (the values come straight from the workflow parameters, in cm):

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

With 300 × 155.4 cm ordered, 330 × 171.05 cm before cutting, 17.35 cm cut from the left and 8.3 cm from the top, the PDF is 3002 × 1556 mm. Its left edge shows the artwork exactly 173.5 mm in from the artwork's left edge, and its top edge 83 mm down. The 1 mm extra on every side comes from scaling, like `enlarge=1` always does. You can add `8bit`, `resample` and `baseline` to the ticket as always.

- **The cut is made with the page size.** What is cut away is no longer printed or shown, but it stays inside the file, so the file is as big as the original.
- **Rounding:** `cutleft + width` may be up to **0.5 mm** more than `fullwidth` (and the same for `cuttop + height`), because the order values are rounded. The cut is then moved in by that amount. If it still sticks out, it is cut at the edge of the artwork and the enlargement fills the page, so there is no white strip.
- **Always `FIXED`:** a wallpaper that goes through is always `FIXED`, because the tool always scales and cuts it. It is never `READY`.
- **What fails (`FAILED`, the task ends with Error):**
  - the proportions of the page differ from `fullwidth` × `fullheight` by more than 1 %;
  - the cut does not fit: `cutleft + width` is more than 0.5 mm over `fullwidth`, or `cuttop + height` over `fullheight`, for example `cut does not fit: cut left 173.5 mm + width 3000 mm is more than the width before cutting 3150 mm`;
  - everything else that fails for `width` and `height` (unreadable file, an `.ai` file, a colour profile that does not fit, ...).
- Every page is cut the same way. If one page fails, the whole file fails.
- A finished PDF wider or taller than about 5 metres (5080 mm) may not open in every PDF program, because PDF pages have a size limit. The tool still makes the file as ordered.
- All sizes in the log and in the result file are in mm, also with `unit=cm`. The page boxes of the new PDF are all the final page; an ArtBox is removed. The rectangles of links and comments move with the page.

### The statuses

| Status | Meaning | Exit code of the file |
|---|---|---|
| `READY` | The tool changed nothing (apart from the enlargement that was asked for) and has no warning. A PDF without images is not a warning here: it is `READY` when it has the right size. | OK |
| `FIXED` | The tool corrected something (a page scaled to the order, a wallpaper scaled and cut (always), an image made 8 bit, resampled, made baseline or saved again), or there is a warning (for example no resolution stored in an image). | OK, or Warning when there is a warning |
| `FAILED` | The file could not be handled: wrong proportions, unreadable, not supported, a colour profile that does not fit the image, a page that cannot be scaled safely. Only the result file is written, no PDF. | Error |

The task still ends with the worst of its files, as before.

### The result file

For each input file the tool writes `<input name without extension>.result.xml` in the output folder, also when the file failed. `card.jpg` gives `card.pdf` and `card.result.xml`. Example, for a PDF of 199.0 × 248.1 mm ordered as 200 × 250 mm with `enlarge=1` (so the PDF becomes 202 × 252 mm):

```xml
<?xml version="1.0" encoding="utf-8"?>
<result>
  <status>FIXED</status>
  <input>313558_1_1_1stk.pdf</input>
  <output>313558_1_1_1stk.pdf</output>
  <details>page 1: 199.0 × 248.1 mm → 200 × 250 mm</details>
  <ordered>200 × 250 mm</ordered>
  <size>202 × 252 mm</size>
</result>
```

| Element | Content |
|---|---|
| `status` | `READY`, `FIXED` or `FAILED`. |
| `input` | The name of the input file. |
| `output` | The name of the first output file: the PDF when `width` and `height` are given. Empty when the file failed. |
| `details` | All messages of the file, separated by `; `, as in the task log. |
| `ordered` | The ordered size (the kept part, before `enlarge`). Empty when the ticket has no `width` and `height`. |
| `size` | The size of the PDF after the tool's work, or `several sizes` when its pages differ. Empty when it is not known (for example when the file failed). |

With `result` on, the log line of each file also shows the status, for example `card.pdf: FIXED: …`.

Two input files with the same name before the dot (`a.jpg` and `a.tif`) in one job would use the same result file. The second one is refused with an Error and gets no result file of its own.

### Routing on the status

In the ticket, make an XML SmartName on `<name>.result.xml` with the XPath `/result/status`, and send the file along the route that matches its value (for example `READY` straight to production, `FIXED` to production with a note, `FAILED` to the error route). Each input file has its own result file, found by its own name. The other elements work the same way, for example `/result/details` for the reason of a failure.

## Task status

| Status | Meaning |
|---|---|
| OK | All files were processed. |
| Warning | All files were written, but something needs a look. For example, an image had no resolution, was enlarged by more than 4 times, a PDF had no images, or the resolution rules in the settings are not valid. |
| Error | At least one file failed. The other files are still written. |

The status of the task is the worst status of its files.

## First test

1. Make a ticket with the Run Script task and no parameters. Send in one or two images.
2. Run it and open the task log (task details).
3. Check the first two lines. They show what AE passed to the script:

   ```
   Inputs: <the input files, separated by ;>
   Output folder: <the output folder>
   ```

4. The lines after that show one result per file, and the last line is `Result: ...`.

If the first two lines do not look right, send them to us.

For the full list of parameters at any time, run `IlluxImageTool.exe --help` on the Script Runner machine.
