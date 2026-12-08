# 分校各表排序設定 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans (or superpowers:subagent-driven-development) to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 使用者在「分校管理」設定五種報表各自的分校順序，匯出照此排列。

**Architecture:** `School` 加四個可空欄位，`ReportExportService.LoadPopulations` 讀出後用單一排序函式處理，百世的寫死清單改用 `OrdinalPS`。

**Tech Stack:** ASP.NET Core 8、EF Core 8 (SQL Server)、DevExtreme DataGrid、NUnit。

**Spec:** `docs/superpowers/specs/2026-12-08-school-report-ordinals-design.md`

## Global Constraints
- 欄位名：`OrdinalGEPT`、`OrdinalPSJ`、`OrdinalPS`、`OrdinalAfterSchool`，型別 `int?`；中文名「英檢順序」「百倍速順序」「百世順序」「課輔順序」，現有 `Ordinal` 顯示為「百瀚順序」。
- 排序鍵：`Region.Ordinal` → (該表順序 ?? `Ordinal`) → `Ordinal`。百瀚只用 `Ordinal`。
- 分支 `develop/portal`；commit/push 只在使用者要求時；不用 `git stash`；測試檔需 `git add -f`；不提交 `obj/` 與 `FolderProfile.pubxml.user`。
- 指令在 `source/` 目錄下執行。
- 正式庫寫入(套 migration)需使用者另行同意，且必須早於部署。

## Review Focus
- 四個新欄位全部留空：匯出順序與現在完全相同。
- 同一區部分分校有填、部分沒填：沒填的用 `Ordinal` 比大小，會與填的值交錯（畫面說明需寫清楚「要排就整區一起填」）。
- 沒有分區的分校：仍排在最後的「未分區」。
- 百世指定單一分校匯出：不論有無 `OrdinalPS` 都列出。
- 分校管理清空某順序欄：存成 null 而非 0。

---

### Task 1: 欄位與 migration

**Files:**
- Modify: `source/schema/Data/Content/School.cs`
- Create: `source/schema/Data/Migrations/<timestamp>_AddSchoolReportOrdinals.cs`（EF 產生）

**Interfaces:**
- Produces: `int? School.OrdinalGEPT / OrdinalPSJ / OrdinalPS / OrdinalAfterSchool`

- [ ] **Step 1:** 在 `School.Ordinal` 之後加四個屬性，`[Display(Name = "...順序"), DataMember]`。
- [ ] **Step 2:** `dotnet ef migrations add AddSchoolReportOrdinals --project schema/Data --startup-project portal/Portal`；預期只有 4 個 `AddColumn<int>(nullable: true)`，若出現其他異動就停下回報。
- [ ] **Step 3:** 在 `Up` 末尾加預填：

```csharp
migrationBuilder.Sql("UPDATE School SET OrdinalPS = 1 WHERE Name = N'中正'");
migrationBuilder.Sql("UPDATE School SET OrdinalPS = 2 WHERE Name = N'東安'");
migrationBuilder.Sql("UPDATE School SET OrdinalPS = 3 WHERE Name = N'莊敬'");
```

- [ ] **Step 4:** `dotnet build portal/PHStatistics.portal.sln`，預期 0 errors。套到本機開發庫（`appsettings.json` 啟用中的連線，先確認不是 20.188.19.77）。

### Task 2: 匯出排序

**Files:**
- Modify: `source/portal/Portal/Services/ReportExportService.cs`（`LoadPopulations`、`_psSchoolOrder`、`SelectPsPopulations`）
- Create: `source/portal/Test/Services/ReportExportServiceSchoolOrderTests.cs`
- Modify: `source/portal/Test/Services/ReportExportServicePsSummaryTests.cs`

**Interfaces:**
- Consumes: Task 1 的四個欄位
- Produces: `private static List<StudentPopulation> OrderForReport(List<StudentPopulation> populations, StudentPopulationType type)`

- [ ] **Step 1: 寫失敗測試**（用反射呼叫，同 `ReportExportServicePsSummaryTests` 寫法）。資料：南京(Ordinal 19, OrdinalPSJ 1)、東湖(21, 3)、內湖(25, 2)，同一區 `Region.Ordinal = 2`；瑞祥(Ordinal 4)在 `Region.Ordinal = 1`；無區分校 X(Ordinal 1)。
  - `PsjUsesPsjOrdinalWithinRegion`：PSJ → 瑞祥, 南京, 內湖, 東湖, X
  - `PhIgnoresOtherOrdinals`：PH → 瑞祥, 南京, 東湖, 內湖, X
  - `FallsBackToOrdinalWhenEmpty`：GEPT（未填）→ 與 PH 相同
- [ ] **Step 2:** 改 PS 測試的 `Pop` helper：依校名給 `OrdinalPS`（中正 1、東安 2、莊敬 3，其他 null）。新增 `ListedByOrdinalPsNotByName`：`OrdinalPS = 1` 的「新分校」即使 0 人也列出且排第一；沒有 `OrdinalPS` 的「中正」0 人則不列出。
- [ ] **Step 3:** `dotnet test portal/Test/Test.csproj --filter "FullyQualifiedName~ReportExportService"`，預期新測試 FAIL。
- [ ] **Step 4:** 實作 `OrderForReport`（無分區排最後），`LoadPopulations` 在 `ToList()` 後呼叫它並移除原本的 `OrderBy`；`SelectPsPopulations` 簽章不變，以 `School.OrdinalPS ?? int.MaxValue` 取代名稱索引，刪除 `_psSchoolOrder`，更新註解。
- [ ] **Step 5:** `dotnet test portal/Test/Test.csproj --filter "FullyQualifiedName~ReportExportService|FullyQualifiedName~PHBySchoolExport"`，預期全部通過。

### Task 3: 分校管理畫面

**Files:**
- Modify: `source/portal/Portal/Areas/Admin/Views/School/Index.cshtml`

**Interfaces:**
- Consumes: Task 1 的四個欄位（控制器用 `JsonConvert.PopulateObject`，不需修改）

- [ ] **Step 1:** 清單欄與編輯視窗：「排列順序」改名「百瀚順序」，後面依序加英檢、百倍速、百世、課輔順序，寬度 100。
- [ ] **Step 2:** 表格上方加一行說明：「各表順序留空時沿用百瀚順序；要調整某一表時，請整個分區一起填。百世順序有填的分校一定會列在百世匯出。」
- [ ] **Step 3:** `dotnet build portal/PHStatistics.portal.sln` 0 errors。用本機開發庫啟動網站，在分校管理設定百倍速順序並清空一欄，確認存檔後重新整理值正確（清空為空白）；匯出百倍速確認順序。無法登入瀏覽器時回報「未做畫面驗證」。

### Task 4: 上線（需使用者同意）

- [ ] **Step 1:** `dotnet ef migrations script AddStudentPopulationItemPreviousItemId AddSchoolReportOrdinals --idempotent --project schema/Data --startup-project portal/Portal -o <scratchpad>/school_ordinals.sql`
- [ ] **Step 2:** 向使用者說明範圍（School 加 4 欄、更新 3 列、`__EFMigrationsHistory` 加 1 列），同意後以 sqlcmd 套到正式庫。
- [ ] **Step 3:** 獨立 SELECT 驗證欄位、3 筆 `OrdinalPS`、history 紀錄，再請使用者部署。
