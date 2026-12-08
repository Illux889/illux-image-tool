# Production status, page size and enlargement: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** AE tickets can pass an ordered page size (and an enlargement); every file then comes out as a PDF of that size, with a `<base>.result.xml` saying `READY`, `FIXED` or `FAILED`.

**Architecture:** New parameters land in `ProcessingOptions`. A pure planner (`PageSizing`) decides per page whether it is right, must be scaled, or fails. PDFs: pages are read (`PdfPages`), the image scanner judges ppi at the ordered size, and `PdfRewriter` writes scaled pages (wrapped content + transformed boxes) together with replaced images in one pass. Images: their print size is planned the same way, the image pipeline runs at the ordered size, and `PdfImageWriter.WriteAtSize` wraps the result in a page of the final size. `BatchRunner` writes the result file per input.

**Tech Stack:** C# / .NET 10, xUnit 2.9, PdfPig (reading), the project's own PDF writers, Magick.NET.

**Spec:** `docs/superpowers/specs/2026-12-08-production-status-and-page-size-design.md`

## Before Task 1

The network temp folder fix (0.3.2) is uncommitted on `fix/network-temp-folder`. With the user's OK: commit it there (`fix: keep the output folder's permissions for temp folders on network shares`), then `git switch -c feat/production-status` from it. All tasks below commit to `feat/production-status`.

## Global Constraints

- Without `width`, `height`, `enlarge` or `result`, every output, message and exit code stays exactly as in 0.3.x.
- Statuses are exactly `READY`, `FIXED`, `FAILED` (upper case) in the result file.
- Result file name: `<input base name>.result.xml`, UTF-8, in the output folder; written also for a failed file.
- Size tolerance: both sides within **0.5 mm** of the ordered size = right size.
- Proportions: scale only if measured and ordered width ÷ height differ by **at most 1 %**; otherwise `FAILED`. Pages are never rotated.
- `enlarge`: more than 0, at most 10 (mm per side); needs `width` and `height`.
- `width`/`height` given → output is always PDF; `width`/`height` also switch on the result file.
- ppi is judged at the ordered size (after scaling to the order, before the enlargement).
- Requested enlargement and image→PDF conversion never by themselves make a file `FIXED`.
- ICC profiles and colours are never changed; a profile that cannot be embedded unchanged → `FAILED`.
- Exit codes: `FAILED` = 2; `FIXED` = 0, or 1 when it has a warning; `READY` = 0.
- Scaling is centred on the measured box; x and y each get their own factor.

## Review Focus

1. Page boxes or `/Rotate` inherited from the `/Pages` node (not on the page itself) → measured and scaled like direct ones. Tests: Task 3 `Read_InheritedMediaBoxAndRotate`, Task 5 `Write_InheritedMediaBox_WrittenOnThePage`.
2. A page with `/Rotate 90` whose displayed size matches the order → right size, factors applied to the swapped page axes. Tests: Task 2 `Plan_Rotate90_UsesDisplayedSize`, Task 6 `Run_Rotate90Page_RightSize_Ready`.
3. A multi-page PDF where only one page is off → that page alone is scaled; one page with wrong proportions fails the whole file. Test: Task 6 `Run_OnePageOfThreeWrong_*`.
4. Content in several streams (`/Contents` array), or a page with no `/Contents` → wrapped correctly. Test: Task 5 `Write_ContentsArray_And_NoContents`.
5. File names with `&`, `<`, Danish letters → valid result XML with the exact names. Test: Task 8 `ResultFile_EscapesNames`.

---

### Task 1: Parameters `width`, `height`, `enlarge`, `result`

**Files:**
- Modify: `src/Illux.ImageTool.Core/Options/ProcessingOptions.cs`, `src/Illux.ImageTool.Core/Options/ParameterParser.cs`, `scripts/ae/IlluxImageTool.bat` (the `:collect` joins)
- Test: `tests/Illux.ImageTool.Tests/ParameterParserTests.cs`, `tests/Illux.ImageTool.Tests/AeScriptTests.cs`

**Interfaces:**
- Produces: `public sealed record PageSize(double WidthMm, double HeightMm, double EnlargeMm);` in `Options`; `ProcessingOptions` gets two trailing members with defaults: `PageSize? Page = null`, `bool WriteResult = false` (so `ProcessingOptions.Default` and existing `new(...)` calls still compile).

- [ ] **Step 1: Write the failing parser tests**

```csharp
[Fact] Parse_WidthHeight_SetsPageAndResult()        // ["width=200","height=250"] → Page == new(200, 250, 0), WriteResult true
[Fact] Parse_Enlarge_SetsEnlarge()                  // + "enlarge=1" → Page.EnlargeMm == 1
[Fact] Parse_DecimalPointAndComma()                 // "width=200.5","height=250,5" → 200.5, 250.5
[Fact] Parse_Result_Alone_OnlyWritesResult()        // ["result"] → WriteResult true, Page null
[Theory] Parse_BadPageValues_Throw(...)             // "width=200" alone; "height=250" alone; "enlarge=1" without size;
                                                    // "width=0"; "width=-5"; "width=abc"; "enlarge=0"; "enlarge=10.5"; "result=yes"
                                                    // → ParameterException whose message names the raw parameter
[Fact] Parse_NoNewParameters_DefaultsUnchanged()    // [] → Page null, WriteResult false
```

- [ ] **Step 2: Run them and see them fail**

Run: `dotnet test tests/Illux.ImageTool.Tests --filter "FullyQualifiedName~ParameterParserTests"`
Expected: compile errors (`PageSize`, `Page`, `WriteResult` do not exist).

- [ ] **Step 3: Implement**

`ParameterParser`: cases `width`, `height`, `enlarge` (value required), `result` (no value). Numbers: replace `,` with `.`, `double.TryParse(NumberStyles.AllowDecimalPoint, InvariantCulture)`; width/height must be > 0 and ≤ 15000 (mm), enlarge > 0 and ≤ 10. After the loop: width xor height → `ParameterException("width and height must be given together.")`; enlarge without them → `ParameterException("enlarge needs width and height.")`. Page set → `WriteResult = true`.

- [ ] **Step 4: Batch wrapper**

Add `width`, `height`, `enlarge` to the `join_value` list in `IlluxImageTool.bat`. Its end-to-end test (`Bat_PassesPageParameters`) is written in Task 8, when there is a result file to look for.

- [ ] **Step 5: Run the parser tests; all pass. Commit**

```bash
git commit -m "feat: width, height, enlarge and result parameters"
```

---

### Task 2: `PageSizing` (pure planning)

**Files:**
- Create: `src/Illux.ImageTool.Core/Options/PageSizing.cs`
- Test: `tests/Illux.ImageTool.Tests/PageSizingTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record PageBox(double X0, double Y0, double X1, double Y1);` (page space, points; normalised so X0 < X1, Y0 < Y1)
  - `public sealed record PageGeometry(PageBox Measured, int Rotate, double UserUnit);` (`Rotate` 0/90/180/270)
  - `public sealed record PageScalePlan(double Sx, double Sy, double Tx, double Ty, double OrderSx, double OrderSy, bool Corrected, string? Change, string? Failure, double FinalWidthMm, double FinalHeightMm);` — `Sx..Ty` the full page-space transform (order + enlargement); `OrderSx/OrderSy` the page-space factors to the ordered size only (1 when within tolerance); `Change` the message when `Corrected`; `Failure` non-null = this page fails.
  - `public static PageScalePlan PageSizing.Plan(PageGeometry page, PageSize order, int pageNumber)`
  - `public static string PageSizing.Mm(double widthMm, double heightMm)` → `"200 × 250 mm"` (numbers `0.#`, invariant culture)
  - constants `ToleranceMm = 0.5`, `ProportionTolerance = 0.01`, `MmPerPoint = 25.4 / 72`.

- [ ] **Step 1: Write the failing tests** (sizes in mm; helper builds a box of w × h mm at the origin)

```csharp
Plan_RightSize_NoChange()            // 200 × 250 vs order 200×250 → Sx=Sy=1, Corrected false, Failure null, Final 200 × 250
Plan_WithinTolerance_NoChange()      // 199.6 × 250.4 → Corrected false, Sx=Sy=1
Plan_WrongSize_SameProportions()     // 199 × 248.1 → Corrected true, OrderSx=200/199, OrderSy=250/248.1,
                                     // Change == "page 1: 199.0 × 248.1 mm → 200 × 250 mm", Final 200 × 250
Plan_Turned_Fails()                  // 250 × 200 → Failure == "page 1 is 250.0 × 200.0 mm, ordered 200 × 250 mm: proportions differ, not scaled"
Plan_Enlarge_IsNotACorrection()      // 200 × 250, enlarge 1 → Sx=202/200, Sy=252/250, Corrected false, Final 202 × 252, OrderSx=OrderSy=1
Plan_Enlarge_IsCentred()             // box [0 0 W H] pt, enlarge 1 → Tx == W/2*(1-Sx), Ty == H/2*(1-Sy)
Plan_WrongSizeAndEnlarge()           // 199 × 248.1, enlarge 1 → Sx=202/199, Corrected true, Final 202 × 252
Plan_Rotate90_UsesDisplayedSize()    // box 250 × 200 mm, Rotate 90, order 200×250 → right size;
                                     // with enlarge 1: Sx (page x = displayed height) == 252/250, Sy == 202/200
Plan_UserUnit_Multiplies()           // box 100 × 125 mm, UserUnit 2, order 200×250 → right size
```

- [ ] **Step 2: Run; expect compile failure.** `dotnet test ... --filter "FullyQualifiedName~PageSizingTests"`

- [ ] **Step 3: Implement `PageSizing.Plan`**

Displayed size = box size × UserUnit × MmPerPoint, swapped for Rotate 90/270. Right size if both |diff| ≤ 0.5. Else proportion check `|((w/h)/(W/H)) − 1| ≤ 0.01`, else `Failure`. Display factors fx = target/measured per displayed axis (target = order, + 2·enlarge for the full transform); page-space factors swap for Rotate 90/270. Centre (cx, cy) of the box: `Tx = cx − Sx·cx`, `Ty = cy − Sy·cy`. Measured numbers in messages use `0.0`, ordered ones use `Mm`.

- [ ] **Step 4: Run; all pass. Commit** `feat: plan page scaling to the ordered size`

---

### Task 3: `PdfPages.Read` (page geometry from a PDF)

**Files:**
- Create: `src/Illux.ImageTool.Core/Pdf/Input/PdfPages.cs`
- Test: `tests/Illux.ImageTool.Tests/PdfPagesTests.cs`

**Interfaces:**
- Consumes: `PageBox`, `PageGeometry` (Task 2).
- Produces: `public sealed record PdfPageInfo(int Number, PdfObjectId Object, PageGeometry Geometry);` and `public static IReadOnlyList<PdfPageInfo> PdfPages.Read(string path)`. Measured box = TrimBox, else CropBox, else MediaBox (CropBox, MediaBox, Rotate inherited through `/Parent`, up to 64 levels, like `PdfImageScanner.PageResources`); Rotate normalised to 0/90/180/270; UserUnit default 1. Failures throw like `PdfImageScanner.Scan` (`UnsupportedImageException("the PDF could not be read (…)")`, encrypted refused).

- [ ] **Step 1: Failing tests** (build PDFs with `TestPdfs.OnePage` and `TestPdfs.Classic`)

```csharp
Read_OnePage_MediaBoxAndTrimBox()     // TestPdfs.OnePage 20 × 25 cm → one page, Measured = its TrimBox/MediaBox, Rotate 0
Read_TrimBoxWins()                    // Classic page with MediaBox 0 0 600 800, TrimBox 10 10 590 790 → Measured == TrimBox
Read_InheritedMediaBoxAndRotate()     // MediaBox and /Rotate 90 only on /Pages → page gets them
Read_RotateNormalised()               // /Rotate -90 → 270; /Rotate 450 → 90
```

- [ ] **Step 2: Run; fail. Step 3: Implement** (open with PdfPig, `AddPageFactory(new PageDictionaryFactory())` as the scanner does; make that factory `internal` in `PdfImageScanner` and reuse it). **Step 4: pass. Commit** `feat: read page boxes and rotation from PDFs`

---

### Task 4: Scanner judges images at scaled page sizes

**Files:**
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfImageScanner.cs` (`Scan`, `Walker.ScanPage`)
- Test: `tests/Illux.ImageTool.Tests/PdfImageScannerTests.cs`

**Interfaces:**
- Produces: `public static PdfScan Scan(string path, IReadOnlyDictionary<int, (double Sx, double Sy)>? pageFactors = null)`; a page's walk starts from matrix `(Sx, 0, 0, Sy, 0, 0)` instead of identity. Default null = today's behaviour.

- [ ] **Step 1: Failing test** `Scan_PageFactors_ScaleDrawnSizes()`: `TestPdfs.OnePage` 20 × 15 cm, factors `{1: (1.5, 2)}` → entry `WidthCm == 30`, `HeightCm == 30` (±0.001).
- [ ] **Step 2: fail. Step 3: implement. Step 4: all scanner tests pass. Commit** `feat: scanner takes page scale factors`

---

### Task 5: `PdfRewriter` writes scaled pages

**Files:**
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfRewriter.cs`
- Create: `src/Illux.ImageTool.Core/Pdf/Input/PdfPageTransform.cs`
- Test: `tests/Illux.ImageTool.Tests/PdfRewriterTests.cs`

**Interfaces:**
- Consumes: `PdfPages.Read` (Task 3) in tests.
- Produces: `public sealed record PdfPageTransform(double Sx, double Sy, double Tx, double Ty);` and
  `public static void Write(string inputPdf, string outputPdf, IReadOnlyDictionary<PdfObjectId, PdfImageStream> replacements, IReadOnlyDictionary<PdfObjectId, PdfPageTransform>? pages = null)`.

Behaviour for each page in `pages`: the page dictionary is written again (`PdfSyntax`) with MediaBox and CropBox (resolved, including inherited ones, written on the page) and BleedBox, TrimBox, ArtBox (when present) transformed by `x' = Sx·x + Tx`, `y' = Sy·y + Ty`; `/Contents` becomes `[pre original… post]` with two new stream objects, `pre` = `q Sx 0 0 Sy Tx Ty cm\n`, `post` = `\nQ\n` (numbers via `PdfObjectWriter.Number`), numbered after the highest object number; each annotation in `/Annots` gets its `/Rect` transformed (an indirect annotation is written again as a replaced object). Page objects and new objects feed the `/ID` hash (ruling Q18) the same way replacements do. Unchanged objects are still copied byte for byte.

- [ ] **Step 1: Failing tests**

```csharp
Write_PageTransform_ScalesBoxesAndDrawing()       // OnePage 20 × 25 cm, transform for enlarge 1 (from PageSizing.Plan) →
                                                  // PdfPages.Read(out): TrimBox == 202 × 252 mm (±0.01), centred;
                                                  // PdfImageScanner.Scan(out): image drawn 20.2 × 25.2 cm
Write_InheritedMediaBox_WrittenOnThePage()        // MediaBox only on /Pages → output page has its own scaled MediaBox
Write_ContentsArray_And_NoContents()              // page with /Contents [a b]; page without /Contents → both readable,
                                                  // PdfPig text/image positions scaled
Write_AnnotationRectMoves()                       // link annotation /Rect [100 100 200 150] → transformed
Write_PagesAndImageReplacements_Together()        // one image replaced and its page scaled in one call → both visible in the output
Write_NoPages_UnchangedBehaviour()                // existing tests keep passing (pages = null)
```

Also add every output PDF to `PdfCheckOutput` like the other rewriter tests, so the CI qpdf check sees them.

- [ ] **Step 2: fail. Step 3: implement. Step 4: all rewriter tests pass. Commit** `feat: rewrite PDFs with scaled pages`

---

### Task 6: `PdfPipeline` checks and scales pages

**Files:**
- Modify: `src/Illux.ImageTool.Core/Pdf/Input/PdfPipeline.cs`, `src/Illux.ImageTool.Core/Imaging/ImagePipeline.cs` (only `PipelineResult`)
- Test: `tests/Illux.ImageTool.Tests/PdfPipelineTests.cs`

**Interfaces:**
- Consumes: `PageSizing.Plan`, `PdfPages.Read`, `Scan(path, pageFactors)`, `PdfRewriter.Write(..., pages)`.
- Produces: `PipelineResult` gains `string? FinalSize = null` (trailing, default null): `PageSizing.Mm(...)` of page 1's final size, or `"several sizes"` if pages differ. `PipelineResult.Changed` for a PDF means **corrected** (an image changed or a page scaled to the order); the requested enlargement alone keeps it false.

With `options.Page` set: read pages, plan each; any `Failure` → throw `UnsupportedImageException` with the failures joined by `; `. Scan with `OrderSx/OrderSy` per page. Rewrite when an image changed **or** any page transform is not identity (including the no-images path, which today copies the file). Page `Change` messages come first in `Messages`. `options.Page` null → today's code path unchanged.

- [ ] **Step 1: Failing tests** (images via `TestImages.Write`, PDFs via `TestPdfs.OnePage` / `Pages`; resolution rules from `ResolutionRules.Defaults`)

```csharp
Run_RightSize_NoImageChange_NotChanged()          // 300 ppi image on a 20 × 25 cm page, order 200×250 → Changed false, "no change needed", FinalSize "200 × 250 mm"
Run_WrongSize_ScaledAndChanged()                  // page 19.9 × 24.81 cm, order 200×250 → Changed true, message "page 1: 199.0 × 248.1 mm → 200 × 250 mm", page 200 × 250
Run_Enlarge_NotChanged_PageEnlarged()             // right size, enlarge 1 → Changed false, output page 202 × 252
Run_PpiJudgedAtOrderedSize()                      // image exactly at a rule's lower edge, enlarge 1 → no resample, Changed false
Run_Turned_Fails()                                // 25 × 20 cm page, order 200×250 → UnsupportedImageException with the proportions message
Run_OnePageOfThreeWrong_OnlyThatPageScaled()      // pages 200×250, 199×248.1, 200×250 → only page 2 message, all pages 200 × 250
Run_OnePageOfThreeTurned_WholeFileFails()
Run_Rotate90Page_RightSize_Ready()                // MediaBox 250 × 200 mm, /Rotate 90, order 200×250 → Changed false
Run_NoImages_StillScaled()                        // NoImages PDF, enlarge 1 → page enlarged, Status Warning ("no images found")
```

- [ ] **Step 2: fail. Step 3: implement. Step 4: all PDF pipeline tests pass. Commit** `feat: check and scale PDF pages to the ordered size`

---

### Task 7: Images become a PDF of the ordered size

**Files:**
- Create: `src/Illux.ImageTool.Core/Batch/ImageToPagePdf.cs`
- Modify: `src/Illux.ImageTool.Core/Pdf/PdfImageWriter.cs`, `src/Illux.ImageTool.Core/Batch/FileProcessor.cs`
- Test: `tests/Illux.ImageTool.Tests/ImageToPagePdfTests.cs`, `tests/Illux.ImageTool.Tests/PdfImageWriterTests.cs`

**Interfaces:**
- Produces:
  - `internal static int PdfImageWriter.Orientation(string imagePath)` (EXIF for JPEG, the TIFF/Magick orientation otherwise; 1 when none).
  - `public static void PdfImageWriter.WriteAtSize(string imagePath, double pageWidthMm, double pageHeightMm, string pdfPath)`: the page as displayed is exactly that size, the image fills it (orientation applied as in `Write`), MediaBox = TrimBox = whole page; **an ICC profile that does not match the image's colour model throws** `UnsupportedImageException("the image's colour profile does not match its colours, so it cannot go into the PDF unchanged")`. `Write` keeps today's fallback.
  - `public static Task<PipelineResult> ImageToPagePdf.RunAsync(string inputPath, string workFolder, string pdfPath, ProcessingOptions options, CancellationToken ct)`.
- FileProcessor: with `options.Page` set and a non-PDF input → `targetImage = null`, `targetPdf = base + ".pdf"`, call `ImageToPagePdf.RunAsync(input, tempDir, tempPdf, …)`.

`ImageToPagePdf`: inspect the image (`SourceImage.Inspect`), orientation; print size = pixels ÷ ppi (no ppi: `missingppi=error` → Error result; otherwise assume 72 with the message `no resolution stored — assumed 72 ppi` (ImagePipeline's own wording) and a Warning — `skip` acts like `72` here). Plan with `PageSizing.Plan(new PageGeometry(box of the displayed size, 0, 1), page, 1)`; `Failure` → Error result with that message (`page 1` → `the image`). Drawn resolution = pixels ÷ (ordered size in inches, mapped back to stored axes for orientation 5–8) when `Corrected`, else the image's own. Run `ImagePipeline.RunAsync(input, workImage, options, drawn, ct)`, then `PdfImageWriter.WriteAtSize(workImage, plan.FinalWidthMm, plan.FinalHeightMm, pdfPath)`. `Changed` = pipeline changed or `plan.Corrected`; `FinalSize` = `PageSizing.Mm(final)`.

- [ ] **Step 1: Failing tests**

```csharp
WriteAtSize_PageIsExactSize()                         // 1000×800 px JPEG → WriteAtSize(…, 250, 200, …) → PdfPages.Read: 250 × 200 mm (±0.01)
WriteAtSize_KeepsJpegBytesAndIccProfile()             // JPEG with an embedded sRGB profile → the PDF's DCT stream == the file's bytes; ICCBased stream == the profile bytes
WriteAtSize_MismatchedProfile_Throws()                // grey image carrying an RGB profile → UnsupportedImageException
Run_RightSize_Ready()                                 // 2362×2953 px at 300 ppi (20.0 × 25.0 cm), order 200×250 → Changed false, PDF 200 × 250 mm
Run_WrongSize_Scaled()                                // same pixels at 296 ppi → Changed true, PDF 200 × 250 mm, message names the sizes
Run_Enlarge()                                         // right size, enlarge 1 → Changed false, PDF 202 × 252 mm
Run_Orientation6_DisplayedShapeCounts()               // stored landscape, EXIF 6 → displayed portrait matches a portrait order
Run_Turned_Fails()                                    // landscape image, portrait order → Error with the proportions message
Run_NoPpi_Assumes72_Warning()
Run_Lab_Fails()                                       // Lab TIFF → Error (existing limit)
FileProcessor_ImageWithPage_OnlyAPdfIsWritten()       // Out has exactly "a.pdf"
```

- [ ] **Step 2: fail. Step 3: implement. Step 4: pass, plus `PdfImageWriterTests` and `BatchTests` unchanged. Commit** `feat: images become a PDF of the ordered size`

---

### Task 8: Result file and status

**Files:**
- Create: `src/Illux.ImageTool.Core/Batch/ProductionStatus.cs`, `src/Illux.ImageTool.Core/Batch/ResultFile.cs`
- Modify: `src/Illux.ImageTool.Core/Batch/FileProcessor.cs` (`FileResult`), `src/Illux.ImageTool.Core/Batch/BatchRunner.cs`
- Test: `tests/Illux.ImageTool.Tests/ResultFileTests.cs`, `tests/Illux.ImageTool.Tests/BatchTests.cs`, `tests/Illux.ImageTool.Tests/CliTests.cs`, `tests/Illux.ImageTool.Tests/AeScriptTests.cs`

**Interfaces:**
- Consumes: `PipelineResult.Changed`, `PipelineResult.FinalSize`.
- Produces:
  - `public enum ProductionStatus { Ready, Fixed, Failed }` and `public static ProductionStatus ProductionStatuses.Of(Status status, bool corrected)`: Error → Failed; Warning or corrected → Fixed; else Ready. `ToText()` → `"READY"`, `"FIXED"`, `"FAILED"`.
  - `FileResult` gains trailing `bool Corrected = false, string? FinalSize = null`, filled by FileProcessor from the pipeline result (`FinalSize` null for image outputs without a page size).
  - `public static void ResultFile.Write(string outputFolder, FileResult result, PageSize? ordered)` → `<input base name>.result.xml`, written to a temp name in the folder and moved into place (overwrite).

XML (one element per value, `XmlWriter`, UTF-8 without BOM, indented):

```xml
<result>
  <status>FIXED</status>
  <input>card.jpg</input>
  <output>card.pdf</output>          <!-- file name of the first output; empty when FAILED -->
  <details>…all messages joined with "; ", as in the log…</details>
  <ordered>200 × 250 mm</ordered>    <!-- empty without width/height -->
  <size>202 × 252 mm</size>          <!-- FinalSize; empty when unknown -->
</result>
```

`<details>` replaces the spec's `<changes>`/`<notes>` pair: the messages do not separate changes from warnings today, and the status already says which kind of file it is (deviation to tell the user).

BatchRunner: when `options.WriteResult`, write the result file after each file; the log line becomes `<file>: <STATUS>: <messages>` (with the existing `ERROR: `/`WARNING: ` prefix kept in front). If writing the result file fails, the file counts as Error and the log says `cannot write the result file (…)`. Without `WriteResult` the log lines are unchanged.

- [ ] **Step 1: Failing tests**

```csharp
ProductionStatus_Of()                                  // (Ok,false)→Ready, (Ok,true)→Fixed, (Warning,false)→Fixed, (Error,*)→Failed
ResultFile_Ready_AllElements()                         // parse with XDocument: status READY, input, output, ordered "200 × 250 mm", size
ResultFile_Failed_NoOutput_DetailsHasReason()
ResultFile_EscapesNames()                              // input "F16_spaces & symbols #1 (100%) [v2] <æøå>.jpg" → loads, exact name back
Batch_WriteResult_OneResultPerInput_AndStatusInLog()   // 3 inputs (right, wrong-size, empty file) → READY/FIXED/FAILED files and log lines; exit 2
Batch_WithoutNewParameters_NoResultFile_LogUnchanged() // existing behaviour
Cli_Ae_PageParameters_EndToEnd()                       // ae "<jpg>;<pdf>" out width=200 height=250 enlarge=1 → two PDFs of 202 × 252 mm and two result files
Bat_PassesPageParameters()                             // from Task 1, now passing
```

- [ ] **Step 2: fail. Step 3: implement. Step 4: all pass. Commit** `feat: result file with READY, FIXED or FAILED`

---

### Task 9: Docs, help text and release notes

**Files:**
- Modify: `src/Illux.ImageTool.Cli/CliHelp.cs`, `docs/ae-setup.md`, `README.md` (AE section: one paragraph + link)
- Create: `docs/release-notes/v0.4.0.md`
- Test: `tests/Illux.ImageTool.Tests/CliTests.cs` (`Cli_Help_PrintsParameterReference` asserts `width=`, `height=`, `enlarge=`, `result`), `DocsTests` (tables intact)

ae-setup.md gets: the four parameters in the parameter table; a "Production status" section (statuses, result file example, the 0.5 mm / 1 % rules, enlargement example 200 × 250 → 202 × 252, image files become PDF, colour profiles kept); how to read `status` with an XML SmartName and route on it (wording kept general: "an XML SmartName on `<name>.result.xml`, XPath `/result/status`"); "use a decimal point, and the PowerShell script". Release notes in the style of `v0.3.1.md`, in plain words.

- [ ] **Step 1: Update the help test; run; fail. Step 2: write help and docs. Step 3: `dotnet test`; all pass. Commit** `docs: production status, page size and enlargement`

---

### Task 10: Whole-branch check

- [ ] Run `dotnet test` (all pass, count reported).
- [ ] Build the CLI and run the user's cases over a UNC path (`\\localhost\C$\…`) in a scratch folder: a 200 × 250 PDF right size (READY), 199 × 248.1 (FIXED), turned (FAILED), with and without `enlarge=1`; a JPEG with an ICC profile (READY, profile bytes kept). Check sizes with `PdfPages.Read` and the result files' `status`.
- [ ] Run `build/check-pdfs-with-qpdf.ps1` if qpdf is installed; otherwise say it was not run.
