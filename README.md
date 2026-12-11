<div align="center">
  <img src="src/StudySuit.PdfReader/Assets/InkWeaver_highres.png" alt="InkWeaver Logo" width="96" />
  <h1>InkWeaver v3</h1>
  <p><strong>Intelligent AI Study Partner, High-Speed PDF &amp; Read-Only PPT Reader &amp; Complete Learning Workspace for Windows</strong></p>

  <p>
    <img alt="Version" src="https://img.shields.io/badge/version-3.0.0-7C4DFF?style=flat-square" />
    <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2010%2F11%20(x64)-0078D4?style=flat-square" />
    <img alt="Framework" src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square" />
  </p>
  <p>Created by <strong>Lord Sattu</strong> • <a href="https://github.com/Lord-Sattu">GitHub Profile</a> • <a href="https://github.com/Lord-Sattu/InkWeaver">Repository</a></p>
</div>

---

## Overview

**InkWeaver v3** combines a GPU-accelerated, multi-tab PDF reader, annotation suite, and Read-Only PowerPoint (`.pptx`/`.ppt`) viewer with a dual-mode AI Study Assistant (local LLMs + cloud APIs + built-in Web AI subscriptions), an ad-free YouTube Study tab with adjustable AI split view, Circle to Search with Windows OCR, a rich Note-Taking Studio, live Study & Current Affairs Feed, an official NCERT Textbooks Library (Classes 6–12), and real-time theme & accent personalisation—packaged into a fast, zero-dependency Windows installer.

---

## Visual Showcase & Features

### 1. InkWeaver Home Dashboard & Study Planner
- **Live Study KPI Cards**: At-a-glance tracking for *Today's Study Time*, *Open Documents*, *Total Annotations*, *To-Do Tasks*, and *Upcoming Events*.
- **Built-in Study Stopwatch**: Start, pause, reset, and log focused study sessions directly to your history.
- **Interactive Study Calendar & Reminders**: Schedule exams, revision blocks, and study events with reminder alerts (*At time*, *5m / 15m / 30m / 1h before*).
- **Study To-Do List & Recent Activity**: Filter tasks (*All*, *Active*, *Done*), resume your last PDF right from the exact page, pin favorite PDFs, and jump to recent highlights & notes.

![InkWeaver Home Dashboard](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204342.png)

---

### 2. High-Speed Multi-Tab PDF & Read-Only PPT Reader
- **Multi-Tab Reading & Drag-and-Drop**: Open multiple PDFs or PowerPoint presentations (`.pptx`, `.ppt`, `.ppsx`, `.potx` in locked Read-Only mode preserving original formatting and ink) side by side, from folders, or via *Open with*.
- **Navigation Sidebar**: Switch instantly between high-DPI *Page Thumbnails*, clickable *Document Outline / Bookmarks*, *Full-Text Search* with match previews, and the *Notes & Annotations Inspector*.
- **Smooth Touch, Trackpad & Wheel Controls**: Native inertial panning, pinch/Ctrl+Wheel zoom, *Fit Width*, *Fit Page*, *Continuous* / *Single Page* layouts, and page rotation.
- **GPU-Accelerated Page Rendering**: Layered paper elevation with PDFium + PdfPig parallel metadata loading for rapid document opening and lag-free scrolling.

![Multi-Tab PDF Reader Workspace](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204405.png)

---

### 3. Circle to Search with AI (Image Capture + Windows OCR)
- **Draw-to-Search Any Region**: Circle any diagram, formula, map, paragraph, or question directly on a PDF page with mouse, touch, or stylus.
- **Instant Image Capture & Clipboard Copy**: Automatically crops the circled region into a high-resolution image and copies it to the Windows clipboard.
- **On-the-Fly OCR Extraction**: Uses the native Windows OCR engine (with vector text fallback) and displays both the captured image preview and extracted text inside a glowing accent-matched modal.
- **One-Click AI Actions**: Trigger *Explain Selection*, *Solve Step-by-Step*, *Web Search & Grounding*, *Generate Practice Questions*, or type a custom question.

![Circle to Search with AI](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204431.png)

---

### 4. Rich PDF Annotations & Markup Suite
- **Full Vector & Ink Toolkit**: *Text Highlight*, *Underline*, *Strikethrough*, *Paint Brush*, *Freehand Draw*, *Rectangle*, *Ellipse*, *Arrow*, *Sticky Notes*, *Text Callouts*, and *Freehand Eraser*.
- **Customizable Styling**: 7 color swatches, adjustable stroke thickness, multi-step *Undo / Redo*, and persistent per-document annotation storage.
- **Export Annotated Notes**: Export your highlights, sticky notes, and comments cleanly in one click.

![Rich PDF Annotations and Markup](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204529.png)

---

### 5. Night Reading Mode & Adjustable Night Light Filter
- **Night Reading Mode**: One-click dark-paper color inversion (`Invert` mode) for comfortable reading in dark environments.
- **Warm Night Light Slider**: Real-time amber blue-light filter slider in the status bar to reduce eye strain during late-night study sessions.

![Night Reading Mode and Night Light](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204543.png)

---

### 6. AI Study Assistant — Studio Mode (Local & Cloud LLMs + 3D Models)
- **Dual Provider Architecture**:
  - **Local LLMs (Offline & Private)**: Built-in support for `llama.cpp` (with auto-setup on port `9931`), `Ollama`, and `LM Studio`.
  - **Cloud & Custom APIs**: Supports OpenAI, Google Gemini, Anthropic Claude, Liquid AI, and any OpenAI-compatible endpoint.
- **Study Persona Presets & Answer Length**: Tailor responses for *General Tutor*, *UPSC (CSE Prelims & Mains)*, *SSC*, *JEE / NEET*, *Academic Research*, or a *Custom Persona*, with *Short*, *Balanced*, or *Detailed* depth controls.
- **Agentic Study Tools**:
  - **Live 360° Interactive 3D Models (Sketchfab)**: Automatically searches and embeds relevance-verified 3D models (e.g., *Nuclear Fission*, *Animal Cell*, *Solar System*, *Human Heart*, *DNA*) with inline orbit/zoom and an **In-App Full-Screen 3D Viewer**.
  - **Mermaid Diagrams, Native Charts & Math Equations**: Renders flowcharts (`graph TD`, `sequenceDiagram`, `flowchart LR`), quantitative bar/line/pie/function charts, and LaTeX math equations natively.
  - **Web Research, Webpage Fetching & Image Search**: Ground answers with cited web sources and Wikimedia/web images (supports Built-in Web search or Tavily API).
  - **PDF Context Tools**: Toggle *Include PDF* so the AI can search pages and read specific sections of your active textbook.
- **Export AI Response to PDF**: Export any rich AI explanation—including formatted headings, tables, charts, Mermaid diagrams, images, and equations—into a publication-grade A4 PDF.
- **Chat History Drawer**: Real persistent chat sessions sorted latest-first with search and instant switching.

![AI Assistant Studio Mode with Interactive 3D Model](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204828.png)

---

### 7. Web AI Providers Mode (Official Subscriptions + Ultra-Low RAM)
- **Use Your Existing Subscriptions**: Switch seamlessly to **ChatGPT**, **Gemini**, **Claude**, **Perplexity**, **DeepSeek**, or **Copilot** right inside the AI sidebar with persistent login sessions across restarts.
- **Compact Header & Browser Controls**: Integrated *Back*, *Forward*, *Refresh*, *Home*, provider dropdown, *Copy PDF Page*, and *Open in External Browser* controls maximize viewport height.
- **Zero-Bloat Dynamic WebView2 Lifecycle**:
  - Single unified Chromium environment (`--renderer-process-limit=1`), disabled `BackForwardCache`, V8 heap limits, DevTools garbage collection, and automatic renderer teardown whenever you switch back to Studio or close the AI sidebar—dropping idle WebView2 RAM from 400+ MB down to near zero while preserving cookies and logins.

![Web AI Providers Mode](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204903.png)

---

### 8. Study & Current Affairs News Feed
- **Curated Exam-Relevant News**: Browse *Daily*, *Weekly*, and *Monthly* stories across *Top Stories*, *Education & Exams*, *Science & Tech*, *Polity & Governance*, *Economy & Business*, *Environment*, and *World Affairs*.
- **Dual Reading Modes**: Toggle between a distraction-free **Study Reader** (with Voice Readout) and the live **Web Source View**.
- **One-Click "Ask AI"**: Send any news article straight to the AI Assistant for competitive-exam analysis and background context.

![Study and Current Affairs Feed](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204608.png)

---

### 9. Official NCERT Textbooks Library (Classes 6–12)
- **68 Official Textbooks**: Browse Physics, Chemistry, Biology, Mathematics, History, Geography, Political Science, Economics, Social Science, and English across Classes 6 to 12.
- **Complete Chapter & ZIP Downloads**: Uses chunked HTTP `Range` ZIP extraction plus verified individual-chapter completion with `%PDF-` validation and retries so every single chapter (`Prelims` + `Ch 01..N` + `Answers`) downloads completely.
- **Offline Chapter Browser**: Expand any downloaded book to launch individual chapters or resume the full book inside InkWeaver.

![NCERT Textbooks Library](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-07%20204621.png)

---

### 10. Ad-Free YouTube Study Hub (Brave-Style Shield & Adjustable AI Split)
- **Brave-Style Ad & Tracker Blocker**: Blocks YouTube video ads, pre-roll/mid-roll overlays, banners, promoted cards, and tracker endpoints with a live **Shield ON • count** counter.
- **Adjustable w.r.t. AI Chat**: Drag the divider bar freely across the WebView2 border or snap instantly with **70:30**, **50:50**, and **35:65** split presets and the **AI Chat** toggle.
- **Split Quick Notes & Timestamps**: Open the resizable Lecture Quick Notes pane beside the video, insert the live playback timestamp (`+ Timestamp`), or save directly into Notes Studio.

![Ad-Free YouTube Study Tab](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-10%20223142.png)

---

### 11. Read-Only PowerPoint Viewer (`.pptx`, `.ppt`, `.ppsx`, `.potx`)
- **True Original Presentation Fidelity**: Managed OpenXML + SkiaSharp engine preserves original slide themes, `<p:clrMap>` color schemes, white/light slide backgrounds, shapes, tables, embedded images, and handwritten PowerPoint ink overlays (`mc:AlternateContent`).
- **Locked Read-Only Protection**: Opens presentations with a **PPTX • Read-Only** lock badge and disables annotation edits/writes while keeping **Pan**, **Text Selection & Copy**, **Full-Text Search**, **Thumbnails**, **Zoom**, **PNG Export**, **Voice Readout**, **Ask AI**, and **Circle to Search** active.

![Read-Only PowerPoint Presentation Viewer](src/StudySuit.PdfReader/imgs/Screenshot%202026-12-10%20223244.png)

---

### 12. Note-Taking Studio, Voice Readout, Personalisation & About
- **Note-Taking Studio**: Dedicated workspace with formatting tools, color swatches, a **Math Equation Editor**, an interactive **Chart Builder**, image insertion, and an inline **Handwriting & Diagram Sketch Pad** (`InkCanvas` with pen, highlighter, and eraser).
- **Neural & Offline Voice Readout**: Listen to PDFs, PPT slides, AI replies, or news articles in *English*, *Hindi Direct (`hi-IN`)*, or *Hindi (Translate + Speak)* with adjustable speed, pitch, and voice presets.
- **Real-Time Personalisation & About Tab**: Switch between *System Default*, *Dark Mode*, and *Light Mode* with Windows accent sync and live WebView theme adaptation, plus a dedicated **About** tab linking directly to the creator ([Lord Sattu](https://github.com/Lord-Sattu)) and the [InkWeaver GitHub Repository](https://github.com/Lord-Sattu/InkWeaver).

---

## Installation (Windows 10 / 11 64-bit)

### End-User Installer (`InkWeaver v3` via Inno Setup)
1. Download or locate [`dist/InkWeaver-v3-Setup.exe`](dist/InkWeaver-v3-Setup.exe).
2. Double-click **`InkWeaver-v3-Setup.exe`** (no separate .NET runtime installation required).
3. Choose your install folder, Desktop shortcut, and `.pdf`/`.pptx`/`.ppt` *Open with* integration, then click **Install**.
4. InkWeaver v3 registers cleanly in Windows **Apps & Features** with Inno Setup's native uninstaller.

**CLI Options (Inno Setup):**
```powershell
# Silent install
InkWeaver-v3-Setup.exe /VERYSILENT /NORESTART

# Silent uninstall
"$env:LOCALAPPDATA\Programs\InkWeaver\unins000.exe" /VERYSILENT /NORESTART
```

---

## Building from Source

- **Prerequisites**: Windows 10/11 (x64), [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), and [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Build & Run (Debug)
```powershell
dotnet build src\StudySuit.PdfReader\StudySuit.PdfReader.csproj -c Debug
dotnet run --project src\StudySuit.PdfReader\StudySuit.PdfReader.csproj
```

### Build the Release Installer (`dist/InkWeaver-v3-Setup.exe`)
```powershell
powershell -ExecutionPolicy Bypass -File installer\build-release.ps1
```

---

## Project Structure

```text
studysuit/
├── src/StudySuit.PdfReader/
│   ├── Assets/                  # Application icons and branding logo
│   ├── Controls/                # Markdown flow host & smooth scroll controller
│   ├── Converters/              # XAML value converters
│   ├── Models/                  # PDF, AI, NCERT, News, Notes, and Planner models
│   ├── Services/                # PDFium/PdfPig, OCR, AI Chat, Web Research, 3D, Voice, WebView2 Memory
│   ├── ViewModels/              # MVVM state management (CommunityToolkit.Mvvm)
│   ├── Views/                   # Settings, Equation Editor, Chart Builder, Note & Password dialogs
│   └── imgs/                    # Feature demonstration screenshots
├── installer/
│   ├── InkWeaver-v3.iss         # Inno Setup 6 installer script (LZMA2 solid compression)
│   └── build-release.ps1        # Automated self-contained Release + ISCC installer builder
└── dist/
    └── InkWeaver-v3-Setup.exe   # Packaged InkWeaver v3 Inno Setup installer
```

---

## Tech Stack
- **UI Framework**: `.NET 8` WPF + `WPF-UI 4.3` (Fluent Design & Mica backdrop)
- **PDF & Graphics**: `PDFtoImage` (PDFium), `PdfPig`, `SkiaSharp`
- **Web & 3D Embeds**: `Microsoft.Web.WebView2`
- **OCR**: `Windows.Media.Ocr` (WinRT)
- **Architecture**: `CommunityToolkit.Mvvm`
