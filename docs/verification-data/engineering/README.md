# Engineering verification on 27 December 2026

CSiBridge 27.1.0.3731, AASHTO LRFD 2020, kN_m_C. Each disposable model had a 24 m span and two design partitions. The reference used the same analyzed source without partitioning. The JSON retains the source, combination assignments, fingerprints and counts. The CSV retains one row per comparison. These are displayed-value comparisons with zero tolerance. The raw matrices retain the provisional status and separate-batch scope of the comparison harness.

| Fixture | Identical controller sets | Additional tied controls at these locations | Missing native controllers | Combined query rows including ties |
|---|---:|---:|---:|---:|
| [Box](box.json) · [rows](box.csv) | 166 | 98 | 0 | 362 |
| [Precast I](precast.json) · [rows](precast.csv) | 500 | 4 | 0 | 508 |
| [Staged steel I](steel-i.json) · [rows](steel-i.csv) | 12 | 212 | 0 | 436 |
| [Staged steel U](steel-u.json) · [rows](steel-u.csv) | 6 | 114 | 0 | 234 |

Box and precast used flexure before cuts from 5 to 12 m, shear after cuts from 12 m to the end, and two stress ranges covering both sides through 6 m and the before side from 17 to 30 m. This selected 2 flexure, 2 shear and 5 stress station sides. The box requests used SerIGroup1/SerIIGroup1 and StrIGroup1/StrIIGroup1. Precast used Ser-I1/Ser-I2 and Str-I1/Str-I2.

Steel used all eight station sides, keeping Mdnc and Mdc in every service and strength partition. DSet1 used SerIGroup1 and StrIGroup1. DSet2 used Ser-I1 and Str-I1. The single combinations overlap the groups, intentionally exercising ties. This evidence covers displayed steel D/C fields and the associated numeric values on the same controller rows. It does not qualify other codes, arbitrary combinations, construction sequences or derived ratios.

The public combined query rejected the [older size-2 box job](../bridge-box-s2.json) with 12 missing minimum-flexure controllers. Its [size-1 replay](../bridge-box-s2-split.json) recovered all 480 reference locations, including those 12, with 804 distinct controller rows. The coarser run remains blocked. Native winners are identified only by matching reference rows. Internal precision is unknown.

## Reproduction

Run each licensed fixture sequentially with `dotnet run --project RegressionTests -c Release -- --bridge-scope KIND OUTPUT`. Use box, precast, steel-i or steel-u for KIND and a fresh output directory for each. Use the logged job ID and uninterrupted reference directory basename with [get_bridge_envelope](../../tools.md#compare-bridge-batches).

The SAP2000 27 and ETABS 22 building fixtures used `--building sap2000` and `--building etabs`. Both verified 18 joints, 26 frame members, six fixed bases, four slabs and 2.5 kN/m² downward pressure in FloorTest. These are generation checks only.

The ETABS 22.7.0 `--wall-audit etabs` fixture analyzed a disposable ACI 318-19 Wall-001 copy. All five cases finished (DEAD, LIVE, ~LLRF, ~ChineseX, ~ChineseY). Analysis alone returned no visible summary. After running Shear Wall Design on the copy, both native pier rows matched the audit in kN_m_C. STORY1/P1 reported a top D/C of 0.546 and a bottom D/C of 1.176. ETABS flagged excessive required bottom flexural steel. The native summary provided no governing combination and no usable positive boundary limits. Spandrel rows and opt-in screens were tested offline.

For the interactive pier check, set CSIX_WALL_UI to an unused absolute file path before running the wall fixture. After the ready message, run Design > Shear Wall Design > Start Design/Check on the isolated example. When finished, create the signal file within ten minutes to compare the audit with the native table. Omit the variable to run the hidden analysis-only check.
