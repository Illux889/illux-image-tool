# Wallpaper Cut Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One Run Script task turns any wallpaper original (PDF or image) into the finished wallpaper PDF: stretched to the size before cutting, cut at the customer's values, then 1 mm bigger on every side, status `FIXED`.

**Architecture:** A new cut planner next to `PageSizing.Plan` gives one page transform (stretch + move + enlargement) plus the final page box. `PdfPageScaler` already draws a page as one Form XObject under a `cm`; it learns to set every box to a given final box. PDFs go through `PdfPipeline` as today; image files are first written as a PDF of the size before cutting, then cut the same way.

**Tech Stack:** C# / .NET 10, PdfPig (reading), the project's own PDF writer (`PdfRewriter`, `PdfPageScaler`), Magick.NET, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-11-wallpaper-cut-design.md` (builds on `docs/superpowers/specs/2026-12-08-production-status-and-page-size-design.md`).

## Global Constraints

- **Tickets without `fullwidth`, `fullheight`, `cutleft`, `cuttop` and `unit` behave exactly as in 0.4.0**: same output, messages, statuses, exit codes. Every existing test keeps passing unchanged.
- The four cut parameters come together and need `width` and `height`; otherwise `ParameterException` naming what is missing.
- `unit=mm` (default) or `unit=cm`, any case; applies to `width`, `height`, `fullwidth`, `fullheight`, `cutleft`, `cuttop`. **`enlarge` is always mm** (0 to 10).
- Size values: decimal point or comma; `fullwidth`/`fullheight` > 0, `cutleft`/`cuttop` ≥ 0; after conversion to mm at most `MaxPageMm` (15,000).
- Measured box in cut mode: **the MediaBox** (inherited), × `/UserUnit`, as displayed. Plain `width`/`height` keeps TrimBox → CropBox → MediaBox.
- Proportions: artwork vs `fullwidth × fullheight`, at most 1 % (+1e-9 slack) or `FAILED`; within → always stretched to exactly that size.
- Cut fit: `cutleft + width ≤ fullwidth` (and top/height); over by at most 0.5 mm (+1e-9) → moved in, then trimmed to the edge if needed; more → `FAILED`.
- Enlargement scales the kept area to `(width + 2·enlarge) × (height + 2·enlarge)`.
- Output boxes: MediaBox = CropBox = TrimBox = BleedBox = the final page `0 0 W H`; no ArtBox.
- A cut wallpaper that does not fail is always `FIXED`. `FAILED` → exit Error (unchanged; the user decided this).
- All sizes in messages and the result file in mm.
- Batch wrapper must join `fullwidth`, `fullheight`, `cutleft`, `cuttop`, `unit` like `width`.
- **Low CPU on this machine:** `dotnet build -m:1`, `dotnet test -m:1 -- xUnit.MaxParallelThreads=1 RunConfiguration.MaxCpuCount=1`; focused `--filter` runs while working, the full suite once at the end of a task.
- Conventional commits on branch `feat/wallpaper-cut`, ending with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. No push.

## Review Focus

1. **An existing `width`/`height` ticket gives a different result** → must not: the plain planner path is untouched (Task 2 test `Plan_WithoutCut_SameAsBefore`).
2. **The batch wrapper splits `cutleft=173.5` at the `=`** → the tool would see an unknown parameter: Task 5 AE script test.
3. **A page with `/Rotate 90`** shows the wrong part → the displayed left/top must be where the cut is measured from: Task 2 and Task 3 tests.
4. **`unit=cm` with decimal commas** (`17,35` from the PowerShell wrapper) → read as 173.5 mm: Task 1 test.
5. **A side that is not cut (`cutleft=0`) with order values that round over the edge** → no white strip: Task 2 test `PlanCut_WidthOverByRounding_CutZero_TrimmedNotBlank`.

---

### Task 1: Parameters `unit`, `fullwidth`, `fullheight`, `cutleft`, `cuttop`

**Files:**
- Modify: `src/Illux.ImageTool.Core/Options/PageSize.cs`
- Modify: `src/Illux.ImageTool.Core/Options/ParameterParser.cs`
- Test: `tests/Illux.ImageTool.Tests/ParameterParserTests.cs`

**Interfaces:**
- Produces: `public sealed record WallpaperCut(double FullWidthMm, double FullHeightMm, double CutLeftMm, double CutTopMm);` and `PageSize(double WidthMm, double HeightMm, double EnlargeMm, WallpaperCut? Cut = null)`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact]
public void Parse_Wallpaper_Cm_AllInMillimetres()
{
    var o = ParameterParser.Parse(["width=300", "height=155,4", "fullwidth=330", "fullheight=171.05",
        "cutleft=17,35", "cuttop=8.3", "unit=CM", "enlarge=1"]);
    Assert.Equal(new PageSize(3000, 1554, 1, new WallpaperCut(3300, 1710.5, 173.5, 83)), o.Page, new PageSizeComparer(1e-9));
    Assert.True(o.WriteResult);
}

[Fact]
public void Parse_UnitCm_PlainOrder_EnlargeStaysMillimetres()
{
    var o = ParameterParser.Parse(["width=20", "height=25", "enlarge=1", "unit=cm"]);
    Assert.Equal(new PageSize(200, 250, 1), o.Page);
}

[Fact]
public void Parse_CutZero_Allowed() =>
    Assert.Equal(0, ParameterParser.Parse(["width=100", "height=50", "fullwidth=100", "fullheight=50", "cutleft=0", "cuttop=0"]).Page!.Cut!.CutLeftMm);

[Theory]
[InlineData("fullwidth=330")]                                   // one to three of the four
[InlineData("fullwidth=330", "fullheight=171", "cutleft=1")]
public void Parse_CutIncomplete_Error(params string[] cut) =>
    Assert.Contains("fullwidth, fullheight, cutleft and cuttop", Assert.Throws<ParameterException>(
        () => ParameterParser.Parse(["width=300", "height=155", .. cut])).Message);

[Fact]
public void Parse_CutWithoutWidth_Error() =>
    Assert.Contains("need width and height", Assert.Throws<ParameterException>(
        () => ParameterParser.Parse(["fullwidth=330", "fullheight=171", "cutleft=1", "cuttop=1"])).Message);

[Theory]
[InlineData("unit=m")] [InlineData("unit")] [InlineData("fullwidth=0")] [InlineData("cutleft=-1")]
[InlineData("cuttop=x")] [InlineData("fullwidth=1501")]  // 1501 cm with unit=cm is above 15,000 mm
public void Parse_CutBadValue_Error(string bad) =>
    Assert.Throws<ParameterException>(() => ParameterParser.Parse(
        ["width=10", "height=10", "fullwidth=20", "fullheight=20", "cutleft=1", "cuttop=1", "unit=cm", bad]));
```

(`PageSizeComparer` is a small test helper comparing the doubles within a tolerance; the cm → mm multiplication is not exact in binary. The bad value comes last and replaces the good one of the same name: today's parser keeps the last value of a repeated name.)

- [ ] **Step 2: Run them to see them fail**
Run: `dotnet test -m:1 --filter "FullyQualifiedName~ParameterParserTests" -- xUnit.MaxParallelThreads=1 RunConfiguration.MaxCpuCount=1`
Expected: FAIL (`WallpaperCut` does not exist).

- [ ] **Step 3: Implement**
Parse the six size values as plain numbers first (sign and syntax checked with `ParseMillimetres`' rules, `allowZero` for `cutleft`/`cuttop`), apply `unit` after the loop (so its place in the list does not matter), then check the limits in mm (messages say "millimetres" when `unit` is mm, "centimetres" when cm). Error texts: `fullwidth, fullheight, cutleft and cuttop must be given together.` and `fullwidth, fullheight, cutleft and cuttop need width and height.` `unit` other than mm/cm: `Invalid value in 'unit=…': expected one of mm, cm.`

- [ ] **Step 4: Run the tests to see them pass**, then the full suite (low CPU).

- [ ] **Step 5: Commit** — `feat: parameters unit, fullwidth, fullheight, cutleft and cuttop`

---

### Task 2: The cut planner

**Files:**
- Modify: `src/Illux.ImageTool.Core/Options/PageSizing.cs`
- Test: `tests/Illux.ImageTool.Tests/PageSizingTests.cs`

**Interfaces:**
- Consumes: `PageSize.Cut` (Task 1); `PageGeometry(PageBox Measured, int Rotate, double UserUnit)` — for the cut the caller passes the **MediaBox** as `Measured`.
- Produces: `public static PageScalePlan PageSizing.PlanCut(PageGeometry page, PageSize order, int pageNumber)` (requires `order.Cut != null`), and `PageScalePlan` gains `PageBox? FinalBox = null` (the final page box in page space; null for the plain planner). For a cut: `Corrected = true`; `OrderSx/OrderSy` = the stretch to the size before cutting (the ppi is judged there); `FinalWidthMm/FinalHeightMm` = `width + 2e`, `height + 2e`.

The math, in displayed mm with origin at the stretched artwork's displayed top-left (`k = UserUnit · MmPerPoint`, `w × h` the displayed size of the MediaBox):

```
fx = FW / w ; fy = FH / h                              // stretch to the size before cutting
proportions: |(w/h)/(FW/FH) − 1| ≤ 0.01 + 1e-9, else Failure
overX = L + W − FW ; overY = T + H − FH                // L = cutleft, T = cuttop, W×H the order
over > 0.5 + 1e-9 → Failure ; 0 < over → L = max(0, L − overX); kw = min(W, FW − L)   (same for T, kh)
ex = (W + 2e) / kw ; ey = (H + 2e) / kh                // the kept area fills the final page exactly
final page (displayed) = (W + 2e) × (H + 2e) mm, its left edge shows stretched-artwork x = L, its top edge y = T
```

Map to page space like `Plan` maps sizes: for `/Rotate` the displayed left and top edges are these sides of the MediaBox — 0: left = x0, top = y1; 90: left = y0, top = x0; 180: left = x1, top = y0; 270: left = y1, top = x1. The transform is axis-aligned (`Sx, Sy, Tx, Ty`, no rotation) and `FinalBox` is `0 0 Wp Hp` in page units (`Wp`, `Hp` = the final size along the page's own x and y axes, ÷ k).

Messages:
- Change: `page {n}: {w:0.0} × {h:0.0} mm → {Mm(FW, FH)}, cut {L0:0.#} mm left and {T0:0.#} mm top to {Mm(W, H)}` (L0/T0 the values as given).
- Proportions: `page {n} is {w:0.0} × {h:0.0} mm, before cutting {Mm(FW, FH)}: proportions differ, not scaled`.
- Fit: `page {n}: cut does not fit: cut left {L0:0.#} mm + width {W:0.#} mm is more than the width before cutting {FW:0.#} mm` (top: `cut top … + height … is more than the height before cutting …`).

- [ ] **Step 1: Write the failing tests** (helper: apply the plan's transform to a point; `Pt(mm) = mm / MmPerPoint`)

```csharp
[Fact]
public void PlanCut_Order356244()   // the user's case: artwork 4442.0 × 2302.0 mm
{
    var page = new PageGeometry(new PageBox(0, 0, 12591.5, 6525.35), 0, 1);
    var order = new PageSize(3000, 1554, 1, new WallpaperCut(3300, 1710.5, 173.5, 83));
    var p = PageSizing.PlanCut(page, order, 1);
    Assert.Null(p.Failure);
    Assert.True(p.Corrected);
    Assert.Equal((3002, 1556), (p.FinalWidthMm, p.FinalHeightMm));
    AssertBox(p.FinalBox, 0, 0, Pt(3002), Pt(1556));
    // The artwork point 173.5 mm from its left and 83 mm from its top (on the stretched artwork) is the page's top-left.
    AssertMaps(p, artworkX: Pt(173.5 / 3300 * 4442.0014), artworkY: Pt(2301.9985 - 83 / 1710.5 * 2301.9985), pageX: 0, pageY: Pt(1556));
    Assert.Equal("page 1: 4442.0 × 2302.0 mm → 3300 × 1710.5 mm, cut 173.5 mm left and 83 mm top to 3000 × 1554 mm", p.Change);
}

[Fact] public void PlanCut_CutZero_NoEnlarge_KeptAreaIsTopLeft() { /* 100×50 artwork, full 110×55, cut 0/0, order 100×50: page shows stretched x 0..100, y top 0..50 */ }
[Fact] public void PlanCut_OverByRounding_MovedIn() { /* full 110, cutleft 10.3, width 100 → left edge shows x = 10.0 */ }
[Fact] public void PlanCut_WidthOverByRounding_CutZero_TrimmedNotBlank() { /* full 100, cutleft 0, width 100.4 → page left = x 0, page right = x 100 (artwork edge), final 100.4 + 2e wide */ }
[Fact] public void PlanCut_OverBy2mm_Fails() { /* Failure == "page 1: cut does not fit: cut left 12 mm + width 100 mm is more than the width before cutting 110 mm" */ }
[Fact] public void PlanCut_WrongProportions_Fails() { /* 100×50 artwork, full 100×100 → proportions message */ }
[Fact] public void PlanCut_AlreadyFullSize_StillCorrected() { /* artwork exactly 110×55 → Corrected, Change not null */ }
[Theory, InlineData(90), InlineData(180), InlineData(270)]
public void PlanCut_Rotated_CutFromDisplayedTopLeft(int rotate) { /* page space box swapped for 90/270; the displayed top-left of the kept area maps to the displayed top-left of the final page, per the side table above */ }
[Fact] public void Plan_WithoutCut_SameAsBefore() { /* Plan(...) for a few existing cases gives FinalBox == null and the same numbers as the existing tests */ }
[Fact] public void PlanCut_OrderFactors_AreTheStretch() { /* OrderSx == 3300/4442.0014, OrderSy == 1710.5/2301.9985 (swapped for 90/270) */ }
```

Fill in the comment-only tests with the exact numbers given in their comments; assert positions to 1e-6 pt.

- [ ] **Step 2: Run to see them fail** (`--filter "FullyQualifiedName~PageSizingTests"`, low CPU flags).
- [ ] **Step 3: Implement `PlanCut`** and the `FinalBox` member (default null, so `Plan` and every existing caller are unchanged).
- [ ] **Step 4: Run to pass**, then the full suite.
- [ ] **Step 5: Commit** — `feat: plan a wallpaper cut for one page`

---

### Task 3: Cut PDF pages

**Files:**
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfPages.cs` (also read the inherited MediaBox)
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfPageScaling.cs` (choose `PlanCut` when `order.Cut` is set)
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfPageTransform.cs`, `PdfPageScaler.cs`
- Test: `tests/Illux.ImageTool.Tests/PdfRewriterTests.cs`, `PdfPipelineTests.cs`, `PdfPagesTests.cs`

**Interfaces:**
- Consumes: `PageSizing.PlanCut`, `PageScalePlan.FinalBox` (Task 2).
- Produces: `PdfPageInfo` gains `PageBox Media` (the inherited MediaBox, corners in order); `PdfPageTransform(double Sx, double Sy, double Tx, double Ty, PageBox? Box = null)`. When `Box` is set, `PdfPageScaler` writes `/MediaBox`, `/CropBox`, `/TrimBox`, `/BleedBox` = `Box` (rounded with its own six-decimal formatter) on the page and removes `/ArtBox`; drawing, form XObject and annotation `/Rect` handling stay as today. When `Box` is null, nothing changes. `PdfPageScaling` in cut mode: plans with `new PageGeometry(page.Media, rotate, userUnit)`, every page is a transform (never identity), `Corrected` true.

- [ ] **Step 1: Write the failing tests**
  - `PdfRewriterTests.Scale_WithBox_AllBoxesAreTheBox_NoArtBox`: a page with MediaBox, CropBox, TrimBox, BleedBox and ArtBox all different, transformed with a `Box` → the four are exactly the box, no `/ArtBox`, `/Contents` and the form as in the existing scale tests.
  - `PdfPipelineTests.Run_Cut_PdfPage`: a `TestPdfs` page of 100 × 50 mm with a known text or rectangle at a known spot; order `PageSize(80, 40, 1, new WallpaperCut(110, 55, 10, 5))` with `WriteResult` → `Status.Ok`, `Changed` true, page 82 × 42 mm, the known spot where the math of Task 2 puts it (PdfPig position, 0.001 mm), message starts `page 1: 100.0 × 50.0 mm → 110 × 55 mm, cut 10 mm left and 5 mm top to 80 × 40 mm`.
  - `PdfPipelineTests.Run_Cut_UsesMediaBox_NotTrimBox`: the same page with a TrimBox 10 mm in on every side → measured 100 × 50 (MediaBox), not 80 × 30.
  - `PdfPipelineTests.Run_Cut_Rotate90`: a `/Rotate 90` page; the displayed kept area is right.
  - `PdfPipelineTests.Run_Cut_ImagesJudgedAtFullSize`: an image drawn 100 mm wide at a ppi just inside a rule, stretched by 1.1 → judged at the stretched size (resampled or not as the rule says), not at the final size.
  - `PdfPipelineTests.Run_Cut_WrongProportions_Fails` and `Run_Cut_DoesNotFit_Fails` → `Status.Error` with the Task 2 messages, nothing written.
- [ ] **Step 2: Run to see them fail** (filters `PdfRewriterTests|PdfPipelineTests|PdfPagesTests`).
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run to pass**, then the full suite. Also run the real file if it is reachable: `IlluxImageTool.exe ae "<copy of Verdenskort tapet sort-hvid.pdf>" <out> width=300 height=155.4 fullwidth=330 fullheight=171.05 cutleft=17.35 cuttop=8.3 unit=cm enlarge=1` → `FIXED`, page 3002 × 1556 mm.
- [ ] **Step 5: Commit** — `feat: cut PDF pages for wallpapers`

---

### Task 4: Cut image files

**Files:**
- Modify: `src/Illux.ImageTool.Core/Batch/ImageToPagePdf.cs`
- Test: `tests/Illux.ImageTool.Tests/ImageToPagePdfTests.cs`

**Interfaces:**
- Consumes: `PdfPageScaling` cut mode (Task 3), `PdfImageWriter.WriteAtSize`.
- Produces: `ImageToPagePdf.RunAsync` handles `options.Page.Cut`: the size check uses `PlanCut` on the displayed image size (as today with `Plan`); the image work is judged at the size before cutting (`OrderSx/OrderSy` along the stored axes); the work image is written with `WriteAtSize(workImage, FW, FH, <temp PDF in workFolder>)`; that one-page PDF is cut with the same code as Task 3 (`PdfPageScaling` + the rewriter's scale path) into `pdfPath`; the temp PDF is removed. Result: `Changed` true, `FinalSize` `Mm(W + 2e, H + 2e)`, messages with `the image` in place of `page 1` as today.

- [ ] **Step 1: Write the failing tests**
  - `RunAsync_Cut_Jpeg`: a 1100 × 550 px JPEG at 254 ppi (110 × 55 mm) with an ICC profile, order `PageSize(80, 40, 1, new WallpaperCut(110, 55, 10, 5))` → Ok, page 82 × 42 mm, the embedded JPEG bytes and ICC bytes identical to the input's, the image drawn so its displayed top-left lies 10 × 82/80 mm left of and 5 × 42/40 mm above the page's top-left (0.01 mm).
  - `RunAsync_Cut_WrongProportions_Fails` (`the image is …: proportions differ`).
  - `RunAsync_Cut_Exif6`: a turned phone photo; the cut is measured on the displayed image.
  - `RunAsync_WithoutCut_Unchanged`: an existing `width`/`height` case still writes the page in one step (no temp PDF left, same bytes as before this change for a fixed input).
- [ ] **Step 2: Run to see them fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run to pass**, then the full suite.
- [ ] **Step 5: Commit** — `feat: cut image files for wallpapers`

---

### Task 5: Batch, AE wrapper and docs

**Files:**
- Modify: `scripts/ae/IlluxImageTool.bat` (add `fullwidth`, `fullheight`, `cutleft`, `cuttop`, `unit` to the `join_value` names)
- Modify: `src/Illux.ImageTool.Cli/CliHelp.cs`, `docs/ae-setup.md`, `README.md`
- Create: `docs/release-notes/v0.5.0.md`
- Test: `tests/Illux.ImageTool.Tests/BatchTests.cs`, `AeScriptTests.cs`, `CliTests.cs` (help text)

- [ ] **Step 1: Write the failing tests**
  - `BatchTests.Batch_Wallpaper_ResultFixed`: a PDF through `BatchRunner` with the Task 3 order and `WriteResult` → `card.result.xml` with `FIXED`, `<ordered>80 × 40 mm</ordered>`, `<size>82 × 42 mm</size>`, log line `card.pdf: FIXED: page 1: … cut 10 mm left and 5 mm top to 80 × 40 mm`, exit OK.
  - `BatchTests.Batch_Wallpaper_DoesNotFit_FailedWithResultFile`: result file `FAILED` with the fit message, no PDF, exit Error.
  - `AeScriptTests`: through `IlluxImageTool.bat`, `width=80 height=40 fullwidth=110 fullheight=55 cutleft=10 cuttop=5 enlarge=1` (and with `unit=cm` and cm values) → the PDF is 82 × 42 mm. Same through the PowerShell script with `cutleft=1,0 unit=cm`.
  - `CliTests`: `--help` lists `unit`, `fullwidth`, `fullheight`, `cutleft`, `cuttop`.
- [ ] **Step 2: Run to see them fail.**
- [ ] **Step 3: Implement** the wrapper change and write the docs:
  - `--help`: the five parameters, one line each; that `enlarge` stays mm.
  - `docs/ae-setup.md`: rows in the parameter table, and a "Wallpaper" part under "Production status": what the four values mean, the example ticket from the design 6.1, that the whole page (MediaBox) is the artwork, the 0.5 mm rounding rule, always `FIXED`, what fails.
  - README parameter list; `docs/release-notes/v0.5.0.md` in the style of v0.4.0 ("What's new in 0.5.0", nothing changes without the new parameters, the files line).
- [ ] **Step 4: Run to pass**, then the **full suite** (low CPU flags).
- [ ] **Step 5: Commit** — `feat: wallpaper parameters in the AE wrapper; docs for 0.5.0`
