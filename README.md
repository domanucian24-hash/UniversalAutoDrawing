# UniversalAutoDrawing

Automated 2D JIS drawing generation tool for SolidWorks 2026 parts (`.SLDPRT`, `.STEP`, `.STP`), targeting .NET Framework 4.8.

## Solution Structure (`UniversalAutoDrawing.slnx`)

- **`UAD.Core`** — Core configuration (`TitleBlockConfig`, `AppSettings`), enums, constants, exceptions, and file logging (`Logger`).
- **`UAD.JIS`** — JIS B 0001 third-angle projection rules, sheet layout templates (`JISDrawingTemplate`), symbols, and annotation/dimension rules.
- **`UAD.Input`** — SolidWorks session connection (`SolidWorksConnection`), document services, file validation, and CAD importers.
- **`UAD.Geometry`** — SolidWorks B-rep analyzers (`HoleAnalyzer`, `SlotAnalyzer`, `ChamferAnalyzer`, `FilletAnalyzer`, `BoundingBoxCalculator`, `EdgeAnalyzer`, `FaceAnalyzer`) and machining dimension planning.
- **`UAD.Drawing`** — Drawing sheet & view layout orchestration (`DrawingSheetManager`), view projection/pruning, ordinate/hole/slot/fillet/chamfer/turning dimensions, and PDF/SLDDRW saving.
- **`UAD.Dimension`** — Dimension models and placement rule placeholders.
- **`UAD.Recognition`** — Feature recognizer interfaces and placeholders.
- **`UAD.Export`** — Drawing export interfaces/placeholders (`DWG`, `DXF`, `PDF`, native SolidWorks).
- **`UAD.UI`** — WinForms desktop application (`MainForm`) with batch part selection, progress tracking, and SolidWorks integration.
- **`UAD.Test`** — Console test runner.

## Requirements

- Windows with **SOLIDWORKS 2026** installed (references `SolidWorks.Interop.sldworks.dll` and `SolidWorks.Interop.swconst.dll` in `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist\`).
- **.NET Framework 4.8** and Visual Studio / MSBuild.

## Build

```powershell
MSBuild.exe UniversalAutoDrawing.slnx /p:Configuration=Debug /p:Platform="Any CPU" /p:RestorePackages=false /m:1
```
