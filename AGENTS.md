# AGENTS.md — WinPDF engineering guide for AI agents and humans

> **Read this file completely before changing any code.** It is the single source of truth for
> architecture, rendering pipeline, coordinate math, conventions and roadmap. If you change any of
> these, update this file in the same commit.
>
> **Mandatory Progress Tracking for AI Agents:** You **MUST** continuously update `AGENTS.md` and
> `TODO.md` as work progresses — marking completed items, documenting architectural decisions and
> file links for what was built, and keeping the remaining task list accurate for future sessions
> and agents.

WinPDF is a modern, lightweight, 100% native PDF reader and annotator for Windows 11, inspired by
the design, UX and feature set of [GNOME Papers](https://gitlab.gnome.org/GNOME/papers), built on
WinUI 3 (Windows App SDK) + C# / .NET 10 (LTS).

---

## 0. Current status & Roadmap

| Step | Target Version | Scope | Status |
|------|----------------|-------|--------|
| 1 | `v0.1.x` | Solution, `.csproj` (unpackaged), `AGENTS.md`, `en-US` / `pt-BR` resources, .NET 10 migration | ✅ Done |
| 2 | `v0.2.x` | Shell: Mica, custom TitleBar, `SplitView` sidebar, `CommandBar`, view-mode selector, MVVM wiring | ✅ Done |
| 3A | `v0.3.x` | `IPdfService` (PDFium, dedicated thread, Zero-LOH/Zero-Copy), coordinate math, LRU caches, lazy sidebar thumbnails | ✅ Done |
| 3B | `v0.4.x` | `PdfPageCanvas` (Win2D), DirectManipulation zoom/pan, hybrid full-page / detail patch, continuous & paged views | ✅ Done |
| 3C | `v0.5.x` | Interactive text selection (`FPDFText_*`), touch gesture suite (slide swipe, long-press selection handles & floating bar, touch scroll scrubber), full-document search (`Ctrl+F`), clickable links (`FPDFLink_*`), GPU highlights | ✅ Done (`v0.5.0` – `v0.5.4`) |
| 4A | `v0.6.0-alpha.6` | Text markups (Highlight, Underline, Squiggly, StrikeOut), speech-bubble Comment Notes (`FPDF_ANNOT_TEXT`), external shapes/ink manipulation (drag-to-move, Copy/Cut/Paste at last click preserving `/AP` Form XObject colors), 6 preset colors, 40-step Undo (`Ctrl+Z`), zero-flicker Annotations sidebar, and PKCS#7 Digital Signatures (`FPDFSigObj_*` + `FPDF_FFLDraw` visual stamps + status bar badge) | ✅ Done (`v0.6.0-alpha.6`) |
| 4B | `v0.6.x` (`0.6.1` – `0.6.5-beta`) | Interactive freehand Pen/Ink drawing (`AnnotationTool.Pen`) with live Win2D wet-ink preview, Eraser tool (`AnnotationTool.Eraser`), vector shapes (`AnnotationTool.Shape`), Marquee multi-select (`AnnotationTool.LassoSelect`), geometry-aware hit-testing, Redo (`Ctrl+Y`), in-place Save (`Ctrl+S`) + unsaved-changes guard, annotation settings (pen button always eraser, hardware-aware touch drawing default, stroke timeout, auto-save), 14 Beta translations, and Microsoft Store `.msixbundle` packaging | ✅ Done (`v0.6.1` – `v0.6.5-beta`) |
| 5 | `v0.7.x` | **Multi-Document Tabbed Shell** (`TabView`, `OpenDocuments` state isolation, background tab RAM/disk hibernation, `Ctrl+T`/`Ctrl+W`/`Ctrl+Tab`, single-instance `.pdf` routing), Share menu, Taskbar Jump List, AcroForms filling, attachment export, persistent bookmarks, auto-updater, and `.msix` Store packaging | 🗓️ Planned (`v0.7.x`) |

Sections marked **(design)** describe the agreed target design not yet implemented. Turn them into
**(implemented)** with file links when the code lands.

---

## 1. Non-negotiable constraints

1. **Stack:** WinUI 3 (Windows App SDK 1.8.x) + C# + .NET 10 (`net10.0-windows10.0.26100.0`,
   minimum OS `10.0.19041.0`). No WPF, no WinForms, no WebView-based UI.
2. **No paid/proprietary PDF components** (no Syncfusion, DevExpress, Apryse, etc.).
   PDF engine = **PDFium** (`bblanchon.PDFium.Win32` binaries + hand-written P/Invoke).
   GPU drawing = **Win2D** (`Microsoft.Graphics.Win2D`).
3. **MVVM** with `CommunityToolkit.Mvvm` (source generators: `[ObservableProperty]`, `[RelayCommand]`).
4. **Strict Performance & Engineering Hierarchy:**
   - **PRIORITY #1 — Zero Idle Consumption (0.0% CPU / 0% GPU when stationary):** Mandatory for mobile battery life and PSR.
   - **PRIORITY #2 — Minimum CPU Usage during Scroll/Zoom:** Always trade controlled RAM (page/bitmap caches) to avoid CPU display list re-traversals.
   - **PRIORITY #3 — Controlled RAM & Zero-LOH:** Predictable LRU limits; never allocate buffers in the Large Object Heap (> 85 KB).
   - **NON-NEGOTIABLE UI PRESERVATION (UI Freeze):** Never degrade or simplify current native WinUI 3 shell layout (Mica Base, 48 DIPs TitleBar, frame navigation, resizable sidebar, 2-column SettingsView).
5. **Zero hardcoded user-visible strings** in XAML or C#. See §6.
6. **All code, identifiers, comments and commit messages in English.** Commit messages MUST follow
   **Conventional Commits** (`<type>(<scope>): <lowercase summary>`, e.g. `feat(ui): ...`, `fix(i18n): ...`,
   `chore(msix): ...`, `docs(todo): ...`). XML docs (`/// <summary>`) on every public/protected type and
   member (the build emits CS1591 warnings for gaps).
7. **Continuous Documentation & Progress Tracking:** Whenever you complete a feature, fix a bug,
   or refine the roadmap, update `AGENTS.md` and `TODO.md` before finishing your task so the next
   agent or conversation has an exact record of what is implemented and what remains.
8. **Floating `<InfoBar>` Legibility Rule:** Any `<InfoBar>` floating over the PDF canvas MUST be
   wrapped in a Fluent 2 Acrylic `<Border>` container (`Background="{ThemeResource AcrylicBackgroundFillColorDefaultBrush}"`,
   `BackgroundSizing="InnerBorderEdge"`, `BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}"`,
   `BorderThickness="1"`, `CornerRadius="8"`, `Translation="0,0,32"`, `<Border.Shadow><ThemeShadow /></Border.Shadow>`,
   with container `Visibility` synced to the `InfoBar`'s `IsOpen`), and the inner `<InfoBar>` MUST set
   `Background="Transparent"`, `BorderThickness="0"`, and override `<InfoBar.Resources>`
   (`InfoBarInformationalSeverityBackgroundBrush`, `InfoBarBackgroundFillColorDefaultBrush`, and
   `InfoBarBorderBrush` = `Transparent`, `InfoBarBorderThickness` = `0`). Never put `BorderThickness` or
   opaque fills directly on `<InfoBar>` itself because WinUI 3's `InfoBar` template renders a double border
   and ~8% informational tint.

---

## 2. Repository layout

```
WinPDF/
├─ AGENTS.md                    ← this file
├─ README.md
├─ WinPDF.sln                   ← platforms: x64, x86, ARM64 (no AnyCPU)
├─ global.json                  ← .NET SDK 10.0.x (rollForward: latestFeature)
├─ Directory.Build.props        ← shared compiler settings (nullable, docs, analyzers)
├─ Directory.Packages.props     ← Central Package Management (ALL NuGet versions live here)
├─ .editorconfig
├─ tools/
│  └─ Check-Resources.ps1       ← verifies en-US / pt-BR key parity
└─ src/WinPDF/
   ├─ WinPDF.csproj             ← WinUI 3, unpackaged, self-contained WinAppSDK
   ├─ app.manifest              ← PerMonitorV2 DPI awareness
   ├─ App.xaml(.cs)             ← entry point, (Step 2) DI container + activation args
   ├─ MainWindow.xaml(.cs)      ← window shell
   ├─ Properties/launchSettings.json
   ├─ Strings/
   │  ├─ en-US/Resources.resw   ← DEFAULT / fallback language
   │  └─ pt-BR/Resources.resw
   ├─ Helpers/                  ← ResourceStrings, ResourceKeys, small utilities
   ├─ Models/            (S2+)  ← plain records: PdfPageInfo, OutlineItem, PdfTextModels, Annotation models
   ├─ ViewModels/        (S2+)  ← ShellViewModel, DocumentViewModel, PageViewModel, ThumbnailViewModel
   ├─ Views/             (S2+)  ← XAML pages / user controls (`DocumentView.xaml(.cs)`, `DocumentView.Touch.cs`, `DocumentView.TouchSwipe.cs`, `DocumentView.Annotations.cs`, `DocumentView.Ink.cs`, `DocumentView.Printing.cs`)
   ├─ Controls/          (S3+)  ← `PdfPageCanvas(.Input/.Touch/.Ink).cs`, `SplitterContainer`, `ThumbnailPresenter`
   ├─ Services/          (S3+)  ← IPdfService, PdfiumService, `PdfiumEngine(.Annotations).cs`, IFilePickerService, IDialogService
   ├─ Rendering/         (S3+)  ← TileCache, PdfiumPageCache, ZoomQuantizer, PageCoordinateTransform, `InkStrokeProcessor`
   └─ Interop/Pdfium/    (S3+)  ← [LibraryImport] declarations, SafeHandles, PDFium enums/structs
```

---

## 3. MVVM architecture **(implemented)**

```mermaid
flowchart LR
  subgraph View["View (XAML + thin code-behind)"]
    MW[MainWindow / ShellView]
    DV[DocumentView]
    PC[PdfPageCanvas - Win2D]
  end
  subgraph VM["ViewModels (CommunityToolkit.Mvvm)"]
    SVM[ShellViewModel]
    DVM[DocumentViewModel]
    TVM[ThumbnailItemViewModel]
    OVM[OutlineItemViewModel]
  end
  subgraph SVC["Services (UI-agnostic, async, thread-safe)"]
    PDF[IPdfService → PdfiumService]
    FP[IFilePickerService]
    DLG[IDialogService]
    TC[TileCache + PdfiumPageCache]
  end
  MW --> SVM
  DV --> DVM
  PC --> DVM
  SVM --> DVM
  DVM --> TVM
  DVM --> OVM
  DVM --> PDF
  PC --> PDF
  PC --> TC
  SVM --> FP
  SVM --> DLG
```

Rules:

- **ViewModels never reference `Microsoft.UI.Xaml.*` types** (except `DispatcherQueue` via an
  injected abstraction). They are unit-testable without a window.
- **Services never touch UI.** They return immutable data (records, byte buffers, `CanvasBitmap`
  is allowed because Win2D resources are device-bound, not thread-bound).
- **DI:** `Microsoft.Extensions.DependencyInjection` configured in `App.xaml.cs`.
  Services are singletons; `DocumentViewModel` is created per open document.
- **Commands:** `[RelayCommand]` (async commands use `AsyncRelayCommand` with cancellation).
- **Observable Properties:** In .NET 10 (C# 13/14) with CommunityToolkit.Mvvm 8.4+, use partial
  property syntax (`[ObservableProperty] public partial T Property { get; set; }`) with XML docs
  `/// <summary>` directly on the property so generated code satisfies `CS1591` without warnings.
- **Code-behind** is allowed only for pure view concerns that cannot be expressed in XAML
  (pointer handling, Win2D draw callbacks, `ScrollViewer.ViewChanged` → forwarded to VM/scheduler).

---

## 4. Rendering pipeline, GPU and touch **(implemented)**

### 4.1 Threads & Idle State

| Thread | Does | Never does |
|--------|------|-----------|
| **UI thread** | Layout, XAML, Win2D draw callbacks (blits cached bitmaps + vector highlights), pointer events | Call PDFium, decode, allocate large bitmaps |
| **Compositor / DManip thread** (system) | Applies pan/zoom transforms to the visual tree on the GPU at display refresh rate | — (not under our control, that is the point) |
| **PDFium render thread** (1, dedicated) | *All* `FPDF_*` calls, rasterization into BGRA buffers, text/search/link queries, save | Touch UI objects, spin-wait, sleep |
| **Thread pool** | `CanvasBitmap.CreateFromBytes` upload to GPU, cache eviction bookkeeping | Call PDFium |

PDFium is **not thread-safe**. `PdfiumService` owns a single long-running thread that consumes
priority channels. Every public `IPdfService` method enqueues a job and returns a `Task`.

**Idle 0.0% CPU & 0% GPU (Priority #1):**
- Prohibited: `CanvasAnimatedControl`, continuous `DispatcherTimer`, polling loops, infinite XAML animations.
- When stationary on screen, `Invalidate()` is **never** called. This allows the CPU to enter Deep
  C-States (C8/C10) and the display panel to activate Panel Self-Refresh (PSR).

### 4.2 Hybrid Level 0 Base, Native-Resolution Detail Patch, and GPU Text/Search Highlights

1. **Level 0 Base Bitmap (`ZoomFactor` ~ `1.0`, unrotated, or fast scroll preview):**
   - Render the complete page in **a single rasterization call** at base resolution (1.0x) using `FPDFBitmap_BGRx` (`3`) grayscale AA (omitting `FPDF_LCD_TEXT` to avoid RGB color fringing) + image-masked post-render text enhancement (`ApplyImageMaskedTextEnhancement` in `PdfiumEngine.cs`: pure 3×3 unsharp mask `DefaultTextSharpenAmount = 0.45`, also configurable via hidden `textSharpenAmount` in `settings.json`, plus code-only `DefaultTextGamma = 1.0` in `PdfiumEngine.cs`, preserving `FPDF_PAGEOBJ_IMAGE` / Form XObject / Stamp regions untouched), uploaded with `CanvasAlphaMode.Ignore`.
   - Displayed via `_baseCanvas` (`CanvasControl`) with `DpiScale = 1.0f` fixed forever.
   - Cached in `TileCache` (`TileKind.FullPage, ZoomStep: 0`). Guarantees no page is ever blank during fast scroll.
2. **Scaled / Rotated Detail Patch (`|ZoomFactor - 1.0| > 0.01` or `RotationAngle != 0`):**
   - Displayed via `_detailCanvas` (`CanvasControl` with `UseLayoutRounding = false`), aligned to window physical pixels via `SnapDetailCanvasToPhysicalPixels` (`_detailTranslate`) for both `< 100%` and `> 100%` zoom so DirectComposition never bilinearly resamples stationary text.
   - On gesture completion (85 ms debounce) or a motionless pause while holding the scrollbar thumb (`400 ms` `IntermediateScrollSettleInterval` without releasing pointer capture):
     - Compute visible page intersection `GetVisibleRectInPageDips()`.
     - Expand with prefetch margin (when zoomed in).
     - Render in **a single high-priority PDFium call** (`RenderAsync`), capped at 4096 px.
     - Upload `CanvasBitmap` (`CanvasAlphaMode.Ignore`) and position `_detailCanvas` (using `NearestNeighbor` when 1:1 with physical pixels).
   - Off-screen pages immediately collapse `_detailCanvas` and release VRAM via `ReleaseHighResPatch()`.
3. **GPU Vector Highlights (`DrawTextOverlays` in `PdfPageCanvas`):**
   - Search match highlights (translucent yellow for page matches, translucent orange + border for active match)
     and interactive text selection (translucent blue with rounded corners) are rendered as Win2D vector primitives
     directly inside `OnBaseCanvasDraw` and `OnDetailCanvasDraw` (after Night Mode bitmap inversion, so highlight
     colors remain legible in both Light and Night Mode with zero extra `CanvasControl` surfaces).
   - Only pages whose selection or active search match changes call `InvalidateOverlays()`, preserving 0.0% idle CPU/GPU.

#### Font Sharpness & Image Preservation Architecture (Empirical Summary)
- **Why `FPDFBitmap_BGRx` (`3`) + `CanvasAlphaMode.Ignore`:** PDFium AGG silently ignores `FPDF_LCD_TEXT` on `FPDFBitmap_BGRA` (`4`). Even though we use grayscale AA, `BGRx` with opaque white fill (`0xFFFFFFFF`) guarantees alpha `255` on every pixel and avoids alpha-premultiplication overhead.
- **Why Grayscale + Masked USM instead of ClearType or `2×` Supersampling:** `pdfium.dll` (`bblanchon.PDFium.Win32`, AGG/FreeType) does not read Windows ClearType (`cttune.exe`) settings and produces noticeable RGB color fringing on small fonts (`6–9 pt`). Pure PDFium grayscale and `2×` supersampling lack stem darkening at `< 100%` zoom. A 3×3 pure Unsharp Mask (`DefaultTextSharpenAmount = 0.45`, code-only `DefaultTextGamma = 1.0` in `PdfiumEngine.cs`) matches/exceeds Edge sharpness without darkening strokes or introducing color fringing.
- **Why `< 100%` Native Detail & `ScrollContentPresenter` Alignment:** Rendering `< 100%` zooms natively via `NeedsDetailPatch` (`|zoom - 1.0| > 0.01`), disabling `UseLayoutRounding` on `_detailCanvas`, and matching WinUI 3 `ScrollContentPresenter`'s integer-pixel centering (`Math.Round(((sv.ViewportWidth - scaledContentW) / 2.0) * rasterScale)`) in `SnapDetailCanvasToPhysicalPixels` eliminated subpixel blur (`diffPx = 0`, `maxDiff = 0` at `100%`, `90%`, `75%`, `65%`).
- **Image Contrast Protection:** The legacy global `ApplyContrastLut` was removed because it crushed 46 shadow levels and 19 highlight levels on photos. `ApplyImageMaskedTextEnhancement` collects `FPDF_PAGEOBJ_IMAGE`, nested `FPDF_PAGEOBJ_FORM` images, and `FPDF_ANNOT_STAMP`/image annotations via `FPDF_PageToDevice` (+2 px margin), skipping them completely (`maxDiff = 0` inside images).

### 4.3 Caches & Lazy Sidebar Loading

- `PdfiumPageCache`: LRU cache on the PDFium render thread holding the last **8 opened `FPDF_PAGE`
  handles** (`FPDF_LoadPage`) along with their companion lazy `FPDF_TEXTPAGE` (`FPDFText_LoadPage`)
  and `FPDF_PAGELINK` (`FPDFLink_LoadWebLinks`) handles. Companion handles are always disposed
  strictly before `FPDF_ClosePage`. Full-document background search (`SearchDocument`) reuses cached
  handles for visible pages and transiently opens/closes uncached pages so the visible LRU is never flushed.
- `TileCache`: LRU keyed by `(documentId, pageIndex, kind, zoomStep, tileX, tileY, renderFlags, rotation, scalePercent)`,
  bounded by **bytes**.

### 4.4 Touch & Precision Touchpad Architecture **(implemented in `v0.5.x`)**

1. **Interactive Horizontal Slide Swipe (`DocumentView.TouchSwipe.cs`):**
   - Active in Paged mode (`!doc.IsContinuous`) and Presentation mode (`F5`) for both 1-finger touch drag and 2-finger Precision Touchpad horizontal swipe (`IsHorizontalMouseWheel && !isShiftDown`).
   - Synchronously translates the current page while revealing `AdjacentSlidePreviewContainer` (`AdjacentLeftPageCanvas` / `AdjacentRightPageCanvas`) pre-populated from `TileCache` Level 0 / `s_slideBuffer`.
   - Includes edge rubber-banding on first/last page and velocity/distance commit vs. cubic ease-out bounce-back. Keyboard arrows, mouse wheel, and `PrevPageZone`/`NextPageZone` remain instant (no animation).
2. **Touch Long-Press Text Selection & Floating Action Bar (`PdfPageCanvas.Touch.cs`, `DocumentView.Touch.cs`):**
   - Holding a finger for `320 ms` within `10 DIPs` over selectable text engages `_isTouchSelecting`, cancels `DirectManipulation`, selects the initial word, and tracks drag selection with draggable start/end handles (`TouchSelectionStartHandle` / `TouchSelectionEndHandle`).
   - Releasing the finger opens the native WinUI 3 `CommandBarFlyout` (`TouchSelectionCommandBarFlyout`) above the selection with Copy, Highlight, Add Comment, Underline, Strikethrough, Squiggly, and 6 preset color swatches.
   - Selected annotations on touch expose a unified non-modal overlay (`TouchAnnotationResizeHandlesCanvas` above `ContinuousScrollViewer` with `ManipulationMode="None"`) containing a `>= 52×52 DIP` body move target (`TouchAnnotationMoveBodyHandle`), corner resize handles (shifted slightly outward on small images to preserve the central move zone), and a non-modal Acrylic floating QuickBar (`TouchAnnotationQuickBarBorder`) so `DirectManipulation` and modal flyout light-dismiss walls never steal touch drags or resizes; dragging a 2nd finger anywhere else on screen (`_touchAnnotPanPointerId`) pans the viewport natively in parallel while keeping the dragged object pinned under Finger 1.
   - Touch hit-testing uses zoom-aware screen-DIP tolerance (`GetTouchAnnotationTolerancePt`, `>= 24 screen DIPs`) so even small comments/text boxes select reliably on a clean tap (while scrolling/swiping never selects); single-finger touch presses/taps on a page update `_lastMouseClickPageIndex` / `_lastMouseClickPdfPt` so Cut/Copy + Paste (`Ctrl+V` or long-press Paste on empty space / text) always anchors at the exact touched location.
3. **Touch Scroll Scrubber Pill (`DocumentView.xaml(.cs)`):**
   - Appears on the right edge of the document viewport exclusively during touch interaction in Continuous mode (`TouchScrollScrubberContainer`, `48×64 DIP` hit target + `26×48 DIP` Acrylic pill + live `TouchScrollPageBubble` badge during 1:1 fast scrubbing), auto-hiding after `2.2 s` of inactivity.

### 4.5 Annotations, Digital Signatures & Undo Architecture **(implemented in `v0.6.0-alpha.6`, remaining items in `v0.6.x`)**

1. **PDFium Annotation & FormFill Pipeline (`PdfiumEngine.cs`, `PdfiumNative.cs`):**
   - All PDFium annotation reads/mutations run strictly on the dedicated PDFium thread.
   - **FormFill Visual Stamps (`FPDFDOC_InitFormFillEnvironment` + `FPDF_FFLDraw`):** Initialized per opened document (`PdfiumFormHandle` disposed strictly before `FPDF_CloseDocument`) and invoked after `FPDF_RenderPageBitmap` so digital signature appearances (`/FT /Sig` widget stamps) and form widgets render identically on Level 0 base bitmaps, high-res detail patches, thumbnails, and print.
   - **Text Markups:**
     - `Highlight`: custom `/AP` stream with `/BM /Multiply` ExtGState (`ca 0.42`) and asymmetric vertical padding (`-6%` bottom, `+10%` top) so highlights wrap text comfortably without colliding across lines.
     - `Underline`: `/AP` stroke positioned at `-6%` below the quad bottom baseline.
     - `Squiggly`: `/AP` continuous sine-wave stroke (`1.15 pt` width) at `-5%` below baseline; UI uses a custom 15×15 Fluent `W` + wavy underline `PathIcon`.
     - `StrikeOut`: `/AP` stroke at `42%` of quad height.
   - **Comment Notes (`FPDF_ANNOT_TEXT`):** Fixed `22×22 pt` speech-bubble vector `/AP` stream with darker border stroke and 2 interior lines.
   - **External Shapes & Ink (`Ink`, `Square`, `Circle`, `Line`, `Polygon`, `PolyLine`, `FreeText`, `Stamp`):**
     - `ReadAnnotCapturedPaths` recursively traverses top-level `/AP` objects and nested `FPDF_PAGEOBJ_FORM` (`5`) Form XObjects (`FPDFFormObj_CountObjects` / `FPDFFormObj_GetObject`), composing affine matrices (`MultiplyMatrix`) and discarding transparent (`sa == 0` / `fa == 0`) hit-test paths.
     - `ReadAnnotColor` resolves the true visual color from captured vector paths first, then `FPDFAnnot_GetColor`, then raw `/AP` content stream operators (`RG`/`rg`, `G`/`g`, `K`/`k` via `FPDFAnnot_GetAP`), and finally subtype defaults.
     - Non-markup annotations can be dragged across the page (`AnnotationMoved` + live `AnnotationDragGhostBorder`) and copied/cut/pasted (`Ctrl+C`, `Ctrl+X`, `Ctrl+V`). Pasting anchors the annotation's top-left corner at the last mouse click position (`PdfPageCanvas.MouseClickedOnPage`, context menu target, or QuickBar light-dismiss cursor position).
2. **Annotation Floating UI & 7 Preset Colors (`DocumentView.xaml(.cs)`):**
   - 7 preset colors: Yellow (`#FFFFE620`), Green (`#FF4CD964`), Blue (`#FF4DA6FF`), Pink (`#FFFF66B2`), Orange (`#FFFF9F40`), Red (`#FFF24C4C`), and Black (`#FF141414`). Selecting a color in any toolbar or selection menu updates `DefaultAnnotationColor` / `ActiveAnnotationColor` without prematurely creating an annotation.
   - `MouseSelectionFlyout`: compact horizontal icon bar + 7 color swatches shown on right-click when text is selected.
   - `AnnotationQuickBarFlyout`: compact Acrylic icon bar offset `20 DIPs` above/below the selected annotation (preventing accidental deletion on double-click/double-tap).
   - `AnnotationEditorFlyout`: Acrylic comment editor with a single top-right `×` close button, Save + Delete buttons on the bottom-left, and 7 color swatches on the bottom-right.
3. **Zero-Flicker Sidebar & 40-Step Undo (`DocumentViewModel.cs`, `AnnotationsTabPage.xaml`):**
   - `RebuildAnnotationsSummary` updates `AnnotationItemViewModel` properties in place (`[ObservableProperty]`) when moving or recoloring annotations, and inserts/removes items individually so `AddDeleteThemeTransition` and `RepositionThemeTransition` animate smoothly without list resets.
   - `_annotationUndoStack` records up to 40 `AnnotationUndoRecord` snapshots (`Created`, `Deleted`, `Modified`) for `Ctrl+Z` (`UndoAnnotationAsync`).
4. **Digital Signatures (`PdfSignatureInspector.cs`, `DocumentPropertiesDialog.xaml(.cs)`):**
   - Inspects all signature fields via `FPDF_GetSignatureCount` and `FPDFSigObj_*`, verifying CMS/PKCS#7 byte ranges and X.509 chains in a provider-agnostic manner.
   - Signatures with intact cryptographic integrity whose root CA is not installed in the local Windows trust store are treated as valid integrity (`IsTrusted = true`, green checkmark in the status bar badge) with an explanatory note in the unified **Document Properties** dialog (`Alt+Enter` or clicking the status bar file size / signature button).
5. **Freehand Pen/Ink, Eraser, S Pen Hover, Pressure & Palm Rejection (`InkStrokeProcessor.cs`, `PdfPageCanvas.Ink.cs`, `DocumentView.Ink.cs`, `PenEraserStateResolver.cs` — implemented in `v0.6.2-alpha.6`, hardened in `v0.6.3+`):**
   - **Unified Wet/Dry WYSIWYG Geometry & Persistence (`InkStrokeProcessor.cs`, `PdfiumEngine.Annotations.cs`):** Both live Win2D wet-ink and PDF `/AP` dry-ink share `PrepareStrokeSamples` (near-point deduplication, pen-lift micro-backtrack trimming, corner-preserving weighted smoothing, and high-fidelity `0.06 pt` pressure-aware RDP), clamped-arm quadratic midpoint `C^1` subdivision (`SubdivideSmoothCenterline` / `BuildUniformCubicCurve`), and hole-free positive-winding tapered-capsule + joint-disc + outer-wedge primitives (`BuildVariableWidthGeometry`) for pressure strokes or cubic Beziers for uniform strokes — eliminating self-overlap winding holes, lift-off spikes, and wet-to-dry choppiness. `MoveAnnotation`, `UpdateAnnotation`, `ResizeAnnotation`, `ReplaceInkAnnotation`, and `CloneExternalAnnotation` preserve `/WinPDFInk` pressure variation and rebuild crisp `/AP` streams across moves, resizes, partial erases, recolors, copy/cut/paste, and undo/redo.
   - **Zero-Flicker Win2D Wet Ink, Hover & Instant S Pen Eraser Switching (`PdfPageCanvas.Ink.cs`, `PenEraserStateResolver.cs`, `DocumentView.TouchSwipe.cs`):** Live wet-ink rendering with a pending-commit queue bridging PDFium bitmap upload (`ReleasePendingInkStroke`, with `_isDetailPatchStale` preserved across `InvalidatePageContent`), live hover nib / pixel-accurate eraser ring cursor (`UpdatePenHoverCursor`, 0.0% idle CPU/GPU when stationary), and `PenEraserStateResolver` combining WinUI `IsEraser` / `IsInverted` / `IsBarrelButtonPressed`, Win32 `GetPointerPenInfo`, and `WM_INPUT` Raw HID `HID_USAGE_DIGITIZER_PEN` switch states to bypass `win32k` mid-hover invert latching where hardware reports live switches.
   - **Dedicated `TouchInkDrawOverlay` (`DocumentView.Ink.cs`, `Canvas.ZIndex="88"`, `ManipulationMode="None"`):** Consumes chronological `GetIntermediatePoints` (120–240 Hz) with real `Pressure`, supports `IsEraser` tip, `IsInverted`, and `IsBarrelButtonPressed` eraser switch, two persisted eraser modes via split dropdown (`PdfEraserMode.Stroke` full-object deletion vs `PdfEraserMode.Point` partial stroke splitting with gesture-coalesced Undo), hardware-detected `HasTouchDigitizer` (`TouchDrawingToggle`) and `HasPenDigitizer` (`StylusAsPenToggle`), `IsStylusAsPenEnabled` direct stylus drawing/erasing in reading mode (`PdfPageCanvas.Ink.cs`), configurable `InkStrokeGroupingTimeoutMs` multi-stroke grouping in `SettingsView`, and dual palm rejection (`ContactRect > 28 DIPs` and pen-proximity exclusion `< 150 DIPs`) that still lets the opposite hand (`> 150 DIPs` away) pan/zoom the viewport simultaneously. Undo/Redo clears `SelectedAnnotation` so restored strokes never retain a stuck selection rectangle.
   - **Full S Pen Parity:** S Pen supports press-drag-release shape drawing on `TouchShapeDrawOverlay` (with palm rejection), DirectManipulation locking on Pen press (`LockManipulationForPenPress` + `_isPenPointerDown` in `DocumentView.TouchSwipe.cs`) for smooth text selection and annotation drag/resize in `Select` mode, non-modal overlay handles + QuickBar (`UseNonModalAnnotationOverlay`), enlarged pen hit tolerances on resize handles (`14 DIPs`) and annotations (`8 pt`), resizable `Ink`, `Line`, and `Arrow` annotations (`PdfAnnotationInfo.IsResizable`), and full text selection / links / comment / text-box / image insertion across all tools.
6. **Non-Digital Signatures (`SignatureStoreService.cs`, `SignaturePickerDialog.xaml(.cs)` — implemented in `v0.6.2+`):**
   - Stores up to 10 reusable PNG signatures in `%LocalAppData%\WinPDF\Signatures\` with `_a`/`_o` transparency suffix, presented in a 2×5 gallery (with a yellow `!` tooltip badge on opaque images) plus a white draw pad with black guide line and pressure/mouse/touch support; inserted as `/Stamp` with `Subject = "Signature"`, page-relative default size, and aspect-locked resizing.

### 4.6 Remaining Roadmap for `v0.6.x` and `v0.7.x` **(design)**

#### Remaining for `v0.6.x` (`v0.6.2+` — Annotation Settings & Polish)
- **Pen & Annotation Settings (`local-todo.md`):**
  - Settings toggles: *"Keep annotation tool active after creation"*, pen multi-stroke grouping timeout, ink smoothing, and Stylus mode (Pen vs. Hand).
- **Completed in `v0.6.3+`:**
  - **Redo (`Ctrl+Y` / `Ctrl+Shift+Z`) & TitleBar/Context Menu UI:** Symmetric `_annotationRedoStack` in `DocumentViewModel` supporting all annotation mutations, rotations, and multi-annotation batches, plus animated `TitleBarRedoBtn` in `MainWindow` and `ContextRedoAnnotationMenuItem` in `DocumentView`.
  - **Direct In-Place Save Hardening (`Ctrl+S`):** Serialized `_saveGate` across `SaveAsync`, `SaveAsAsync`, and `TryAutoSaveAsync`, with automatic `SaveAsAsync` fallback when the target file is read-only or locked.
  - **Double Page Toggle Hover Fix (`App.xaml`):** Replaced inline `<StaticResource>` `ToggleButton.Resources` overrides with `SubtleToggleButtonStyle` (`ThemeResource` visual states) across `DocumentView.xaml` and `MainWindow.xaml`.
  - **Scheme-Aware Non-Web Link Dialogs (`ShellViewModel.cs`):** Dedicated localized confirmation dialogs for `mailto:`, `tel:`/`callto:`, `sms:`, `geo:`/`bingmaps:`, `ftp:`/`ftps:`, and common external app protocols (`webcal:`, `irc:`, `skype:`, `msteams:`, `whatsapp:`, `tg:`, `zoommtg:`).
  - **Privacy-Preserving Diagnostic & Crash Logging (`IDiagnosticLogService` / `DiagnosticLogService.cs`):** Always-on local logging under `%LocalAppData%\WinPDF\logs\winpdf.log` with bounded storage (`512 KB` per file, up to `3` rotated archives, `14`-day retention, `2 MB` total cap), strict PII redaction (file paths, usernames, machine names, emails, URLs, and legacy `crash.log` cleanup), in-memory anonymous breadcrumbs, post-crash recovery `InfoBar` notice, and a **Diagnostic logs** card in `SettingsView` (`Open logs folder`, `Export report…`, `Report bug (GitHub)`, `Clear logs`) visible in Alpha/Beta builds and on stable builds whenever a crash is recorded.
  - **Git-Native Translations & AI Beta Language Toggle (`AppLanguageCatalog.cs`, `translations/*.json`, `tools/Sync-Translations.ps1`, `TRANSLATING.md`):** Side-by-side English/translation JSON files (`pt-BR` ready; 14 AI-translated Beta languages: `de-DE`, `es-ES`, `es-419`, `fr-FR`, `it-IT`, `nl-NL`, `pl-PL`, `tr-TR`, `ru-RU`, `uk-UA`, `zh-CN`, `zh-TW`, `ja-JP`, `ko-KR`), placeholder + JSON/RESW sync validation in `tools/Check-Resources.ps1` and `.github/workflows/check-resources.yml`, dual-licensed PR template (`.github/pull_request_template.md`), and an Alpha/Beta-only **Enable AI translations (Beta)** toggle in `SettingsView` (`AppSettings.EnableAiBetaTranslations`).
- **Completed in `v0.6.1`:**
  - Square active-page thumbnail border in `ThumbnailsTabPage.xaml` (`CornerRadius="0"`, `Margin="-1"`) matching exact page bounds without rounded corner bleed.
  - Full-titlebar drag & double-click maximize/restore (`SetTitleBar(AppTitleBar)` + `InputNonClientPointerSource` passthrough rects for interactive buttons only) so the WinPDF icon & title area supports native window drag and double-click.
  - Enlarged proportional search match highlight padding in `PdfPageCanvas.DrawTextOverlays`.
  - Top-bar **Insert** menu (`InsertMenuBtn` in `MainWindow.xaml` between `AnnotationToolsToggleBtn` and `DocumentMenuBtn`) with **Add Comment**, **Add Text** (inline zoom-scaled transparent editor directly over the PDF page with coupled Acrylic formatting mini-bar `12 DIPs` above/below, universal PDF Standard-14 `Arial / Helvetica` family with Regular/Bold/Italic/BoldItalic via `FPDFText_LoadStandardFont`, font size `8–72 pt`, underline, and color, exact-union `FPDFPageObj_GetBounds` sizing + `FPDF_ANNOT_STAMP` persistence with `/WinPDFStyle`, drag-to-move, Copy/Cut/Paste, re-editing, and Undo), and **Insert Image** (`FPDF_ANNOT_STAMP` via `FPDFPageObj_NewImageObj` + `FPDFImageObj_SetBitmap`, supporting PNG alpha, drag-to-move, interactive corner-handle resizing with aspect-ratio lock + `Shift` free-form override, Copy/Cut/Paste, Undo, 20 MB file size cap, and PDF persistence), plus disabled placeholder for **Insert Signature**.
  - Annotation toolbar **Stroke Thickness** flyout (`ToolbarStrokeThicknessButton` with `1–12 pt` slider + live colored thickness preview) and **Geometric Shapes** split button (`ToolbarShapeButton` remembering `LastUsedShape` + chevron dropdown for **Line**, **Arrow**, **Rectangle**, and **Ellipse**; 2-click start/end with mouse, drag-to-size with touch, `Shift` snapping to 45°/90° straight lines/arrows and 1:1 squares/circles, live Win2D preview, PDFium `/Line` / `/Square` / `/Circle` persistence, move, recolor, resize for Rectangle/Ellipse, Copy/Cut/Paste, and Undo).
  - Annotations sidebar **Comment-only Filter** `CheckBox` (`FilterCommentsOnly`, showing only Text Boxes, Sticky Comments, and annotations with non-empty comment text) + fluent `ToggleButton` state on `AnnotationToolsToggleBtn`.
  - Split-screen sidebar re-open support (`SidebarManualMinWindowDip = 718.0`, `MinSidebarWidth = 218.0` in `MainWindow.xaml.cs`): the sidebar still auto-closes when the window shrinks below `950 DIPs`, but can be manually re-opened down to `718 DIPs` (e.g., half-screen on a `2880×1800` display at `200%` DPI), preserving at least `500 DIPs` for the document area and automatically collapsing the bottom status bar items (`ShellViewModel.IsDocumentAreaNarrow`) whenever the open sidebar leaves `< 720 DIPs` for the document viewport.

#### Planned for `v0.7.x` (Multi-Document Tabbed Shell & Platform Integration)
- **Multi-Document Tabbed Architecture (`v0.7.0`):**
  - **Architectural Readiness (Why `v0.6.x` was built per-document):** `DocumentViewModel` is already a self-contained per-document state container (`DocumentId`, `Pages`, `CurrentPageIndex`, `ZoomFactor`, `IsContinuous`, `IsDoublePage`, `LastVerticalOffset`, `LastHorizontalOffset`, search state, `AnnotationsSummary`, `_annotationUndoStack`, and `Signatures`), while `TileCache` and `PdfiumPageCache` are already keyed by `(documentId, pageIndex, ...)`.
  - `ShellViewModel.OpenDocuments` (`ObservableCollection<DocumentViewModel>`) + active `CurrentDocument` switching with full per-tab state isolation (page, zoom, view mode, scroll offsets, search, sidebar, and undo/redo history).
  - Native WinUI 3 `TabView` in `MainWindow.xaml` with dirty indicator (`•` when `HasUnsavedChanges`), `+` button, middle-click close, `Ctrl+T`, `Ctrl+W`, `Ctrl+Tab` / `Ctrl+Shift+Tab`, multi-file open/drop, and session restore in `AppSettings`.
  - Inactive tab RAM suspension / disk hibernation to keep memory footprint flat across many open tabs, plus deterministic per-tab disposal (`CloseDocumentAsync`, `_tileCache.RemoveDocument(docId)`).
  - Single-instance `.pdf` file activation routing (`AppInstance.FindOrRegisterForKey`), Windows Share menu, Taskbar Jump List (recent files), attachment export (`FPDFAttachment_GetFile`), persistent user bookmarks (`bookmarks.json`), basic AcroForms filling, diagnostic log button in Settings, beta language selector, GitHub Releases auto-updater, and `.msix` Store packaging.

---

## 5. Coordinate systems and transformation matrices

| Space | Unit | Origin | Y axis |
|-------|------|--------|--------|
| **PDF user space** | point = 1/72 in | bottom-left of MediaBox (CropBox may be offset) | up |
| **Page DIP space** | DIP = 1/96 in | top-left of the visible (cropped) page | down |
| **Content DIP space** | DIP | top-left of the ScrollViewer content (all pages laid out) | down |
| **Viewport DIP space** | DIP | top-left of the ScrollViewer viewport | down |
| **Physical pixels** | px | top-left of viewport | down |

`PageCoordinateTransform` provides `ToPage(Vector2)`, `ToPdf(Vector2)`, `ToPageRect(PdfRect)`, and
`ToPdfRect(Rect)` accounting for `CropBox ∩ MediaBox` origin offsets (`OriginXPt`, `OriginYPt`),
intrinsic page `/Rotate`, and user view rotation (`0°`, `90°`, `180°`, `270°`).

---

## 6. Internationalization

- Resources: `src/WinPDF/Strings/<lang>/Resources.resw`, MRT Core (`Microsoft.Windows.ApplicationModel.Resources`).
- **`en-US` is the default/fallback** (`<DefaultLanguage>` in the csproj). `pt-BR` must have
  **exactly the same keys**. Run `pwsh tools/Check-Resources.ps1` before committing.

---

## 7. Build, run, verify

Prerequisites: Windows 10 19041+ (Windows 11 recommended for Mica), **.NET SDK 10.0.100+**.

```powershell
# Restore + build (x64 is the default platform; x86 / ARM64 also supported)
dotnet build WinPDF.sln -c Debug -p:Platform=x64

# Run (unpackaged, self-contained Windows App SDK)
.\src\WinPDF\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\WinPDF.exe [path\to\file.pdf]

# Resource key parity check
pwsh .\tools\Check-Resources.ps1

# Dual-build MSIX / Microsoft Store .msixbundle (x64 + ARM64, requires Assets\Store\ PNGs)
pwsh .\tools\Package-Msix.ps1 -ForStore        # unsigned bundle for Partner Center
pwsh .\tools\Package-Msix.ps1 -DevSign         # self-signed bundle for local sideload testing
```

### Dual-Build & MSIX Runtime Readiness (`0.6.4-beta+`)

- **Dual-build (`src/WinPDF/WinPDF.csproj`):** Unpackaged (`WindowsPackageType=None`) remains the default for local Debug, Release, portable ZIP, and Inno Setup builds (`BuildMsix=false`). Passing `-p:BuildMsix=true` switches to `WindowsPackageType=MSIX` and activates `src/WinPDF/Package.appxmanifest` without affecting unpackaged builds.
- **Package identity detection (`src/WinPDF/Helpers/PackageIdentityHelper.cs`):** `PackageIdentityHelper.IsPackaged` queries `GetCurrentPackageFullName` once so runtime shell integration adapts cleanly between unpackaged and MSIX execution.
- **Taskbar & Jump List (`src/WinPDF/Interop/Shell/TaskbarShellIntegration.cs`):** Unpackaged builds register explicit `AppUserModelID`, window relaunch properties, and `ICustomDestinationList` Jump Lists; packaged MSIX builds skip manual AUMID/window property overrides and update Jump Lists via `Windows.UI.StartScreen.JumpList`.
- **MSIX File Activation (`src/WinPDF/App.xaml.cs`):** `OnLaunched` checks `AppInstance.GetCurrent().GetActivatedEventArgs()` (`ExtendedActivationKind.File`) before falling back to command-line arguments, and respects `--new-window` from `args.Arguments`.

---

## 8. Release Notes & Packaging Convention

When preparing a release package (via `tools\Package-Release.ps1` for both `x64` and `ARM64`):

1. **Inspect the latest GitHub Release first (`gh release view <latest-tag>`):** Always check the most recent published release before writing a new draft so the formatting stays 100% consistent.
2. **Draft a temporary editable Markdown file first** in the gitignored local workspace (`local\release-notes-draft.md` or `local\RELEASE_NOTES_<version>.md`, gitignored via `local/` and `RELEASE_NOTES_*.md`) so the user can review and edit the text before publishing the GitHub Release (and remove it once published).
3. **Scope notes & binaries strictly to the target release:** If `main` has already moved on to the next version (e.g. `main` is `0.6.4-beta` while releasing `0.6.3-alpha.6`), **never** change `Directory.Build.props` on `main` or package `main` for the older version — write the release notes strictly from commits up to that version's cut point and build its `x64` / `ARM64` packages from an isolated worktree of that frozen commit.
4. **Standard Release Body Format (matching `v0.6.2-alpha.6`):**
   - Start directly with a concise opening summary paragraph (`WinPDF **<version>** ...`) — **no** `# Title` heading or `## Highlights` wrapper inside the release body.
   - Group changes into `###` sections separated by `---` horizontal rules, with short bullet points focused on end-user impact (avoid internal method names, line counts, or file splits).
   - Always end with `---` and the standard 3-column `### Downloads` Markdown table:

     ```markdown
     ### Downloads

     | Package | Architecture | Description |
     |---|---|---|
     | **`WinPDF-Setup-<version>-win-x64.exe`** | x64 | **Installer** — Automatic file association, Start Menu shortcut, and uninstaller. |
     | **`WinPDF-<version>-win-x64.zip`** | x64 | **Portable Standalone** — Unzip and run `WinPDF.exe` directly without installation. |
     | **`WinPDF-Setup-<version>-win-ARM64.exe`** | ARM64 | **Installer** — Automatic file association, Start Menu shortcut, and uninstaller. |
     | **`WinPDF-<version>-win-ARM64.zip`** | ARM64 | **Portable Standalone** — Unzip and run `WinPDF.exe` directly without installation. |
     ```

### Versioning Convention (GitHub + Microsoft Store MSIX)

`<Version>` in `Directory.Build.props` is the single source of truth across the app UI, Git tags, GitHub Releases, Inno Setup, portable ZIPs, and MSIX builds:

- **Alphas (GitHub-only rapid testing):** `Major.Minor.Patch-alpha.1`, `Major.Minor.Patch-alpha.2`, … (e.g., `0.7.0-alpha.1`, `0.7.0-alpha.2`). Alphas are not uploaded to the Microsoft Store, preserving the clean base `Major.Minor.Patch` for Beta.
- **Betas (GitHub Pre-release + Microsoft Store direct-link):** `Major.Minor.Patch-beta` with **no trailing `.1`** (e.g., `0.6.4-beta`, `0.6.5-beta`, `0.7.0-beta`, `0.7.1-beta`). Bump the patch number for each Store submission so Store versions always increase strictly.
- **Stable (GitHub Latest + Microsoft Store public):** `Major.Minor.Patch` (e.g., `1.0.0`).
- **Microsoft Store MSIX (`Package.appxmanifest`) mapping:** Strip any `-beta` / `-alpha.*` suffix and append `.0` (`0.6.4-beta` → `0.6.4.0`, `0.7.0-beta` → `0.7.0.0`, `1.0.0` → `1.0.0.0`). The 4th digit (`Revision`) always stays `0` as required by the Microsoft Store.

