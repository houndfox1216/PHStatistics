using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using NPOI.SS.UserModel;
using NPOI.SS.Util;
using NPOI.XSSF.UserModel;
using PHStatistics.Content;

namespace PHStatistics.Portal.Services;

/// <summary>
/// 人數表匯出服務，產生與匯入格式完全相容的 Excel 檔案。
/// </summary>
public class ReportExportService {
    private readonly DataContext _context;

    public ReportExportService() => _context = new DataContext();

    // ── PSJ / AS 對照表（與 HomeController 保持一致）─────────────────────────

    private static readonly string[] _gradeOrder = {
        "一年級","二年級","三年級","四年級","五年級","六年級",
        "國一","國二","國三","高一","高二","高三"
    };

    private static readonly Dictionary<string, int[]> _psjCourseIds = new() {
        ["MP"] = new[] {145,146,147,148,149,150,151,152,153,154,155,156},
        ["MS"] = new[] {145,146,147,148,149,150,151,152,153,154,155,156},
        ["SP"] = new[] {195,196,197,198,199,200,201,202,203,204,205,206},
        ["SS"] = new[] {195,196,197,198,199,200,201,202,203,204,205,206},
        ["N"]  = new[] {171,172,173,174,175,176,177,178,179,180,181,182},
        ["L"]  = new[] {183,184,185,186,187,188,189,190,191,192,193,194},
        ["W"]  = new[] {159,160,161,162,163,164,165,166,167,168,169,170},
    };

    private static readonly Dictionary<string, int[]> _asCourseIds = new() {
        ["AS"] = new[] {245,246,247,248,249,250,251,252,253,254,255,256},
        ["EP"] = new[] {295,296,297,298,299,300,301,302,303,305,306,307},
        ["EG"] = new[] {295,296,297,298,299,300,301,302,303,305,306,307},
        ["N"]  = new[] {271,272,273,274,275,276,277,278,279,280,281,282},
        ["L"]  = new[] {283,284,285,286,287,288,289,290,291,292,293,294},
        ["W"]  = new[] {259,260,261,262,263,264,265,266,267,268,269,270},
        ["MP"] = new[] {378,379,380,381,382,383,384,385,386,387,388,389},
        ["MG"] = new[] {378,379,380,381,382,383,384,385,386,387,388,389},
        ["SP"] = new[] {428,429,430,431,432,433,434,435,436,437,438,439},
        ["SG"] = new[] {428,429,430,431,432,433,434,435,436,437,438,439},
    };

    private static ClassType PsjColType(string code) => code switch {
        "MP" or "SP" => ClassType.Personal,
        "MS" or "SS" => ClassType.SubGroup,
        _ => ClassType.General,
    };

    private static ClassType AsColType(string code) => code switch {
        "EP" or "MP" or "SP" => ClassType.Personal,
        "ES" or "MS" or "SS" => ClassType.SubGroup,
        _ => ClassType.General,
    };

    // ── 主入口 ───────────────────────────────────────────────────────────────

    /// <param name="schoolIds">限定分校 Id（null = 所有分校）</param>
    public byte[] Export(StudentPopulationType type, int year, int week,
                          IList<int> schoolIds = null) {
        // 單一分校（非管理員只能看自己分校、或admin指定單一分校）：改成「每週一列」格式，
        // 涵蓋該分校整學年至今累積的週次，而不是跟全分校匯出一樣「每分校一列、單一週次」。
        if (type == StudentPopulationType.PH && schoolIds?.Count == 1) {
            return ExportPHBySchool(year, week, schoolIds[0]);
        }

        var populations = LoadPopulations(type, year, week, schoolIds);
        if (populations.Count == 0) return Array.Empty<byte>();

        var wb = new XSSFWorkbook();

        var courses = type switch {
            StudentPopulationType.PSJ or StudentPopulationType.AfterSchool => null,
            // PH/GEPT/PS的IsSum合計/分析課程在DB裡幾乎全部Published=0，總表現在要把它們一併列出，需繞過Published過濾
            StudentPopulationType.PH or StudentPopulationType.GEPT or StudentPopulationType.PS => LoadCourses(type, publishedOnly: false),
            _ => LoadCourses(type)
        };

        switch (type) {
            case StudentPopulationType.PH: {
                var regionGroups = GroupByRegion(populations);
                // 去年同期/總計/分析 與 114年/115年 比較區塊只出現在最後一個分區頁籤，需要114年同週與跨報表資料
                var summaryData = LoadPhSummaryData(year, week, schoolIds, populations);
                for (int i = 0; i < regionGroups.Count; i++) {
                    var (regionName, regionPopulations) = regionGroups[i];
                    var sheet = wb.CreateSheet(regionName);
                    bool isLastRegion = i == regionGroups.Count - 1;
                    BuildSheetPH(sheet, regionPopulations, courses, year, week,
                        $"{year}年第{week}週百瀚英語{regionName}分校人數統計表",
                        isLastRegion ? populations : null, isLastRegion ? summaryData : null);
                }
                break;
            }
            case StudentPopulationType.GEPT: {
                var sheet = wb.CreateSheet("英檢");
                BuildSheetGEPT(sheet, populations, courses, year, week);
                break;
            }
            case StudentPopulationType.PS: {
                var sheet = wb.CreateSheet("PS");
                BuildSheetPS(sheet, SelectPsPopulations(populations, schoolIds), courses, year, week);
                break;
            }
            case StudentPopulationType.PSJ: {
                // 總表需要本學年第1週到本週的資料
                PsjReportSheets.Build(wb, LoadPsjHistory(year, week, schoolIds), year, week);
                break;
            }
            case StudentPopulationType.AfterSchool:
                BuildSheetAS(wb, populations, year, week);
                break;
        }

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // ── PH ───────────────────────────────────────────────────────────────────
    // Row 0: 標題
    // Rows 1-3: col 0=分校(合併3列)、col 1=類型(合併3列)、col 2+=科別→課程，每科末尾加「合計」欄
    // Row 4+: 每校兩列（小=SubGroup、三=V3），各科末自動加總

    // 2026-08-02：欄位改成完整Course清單（含IsSum合計/上週人數/與上週相比/去年同期比/新生/流失/總班數等），
    // 比照 BuildSheetPHBySchool 的做法——這些課程本身就在正確的Ordinal位置上，不用再自行合成部門「合計」欄。
    // 呼叫端(Export())需傳入 LoadCourses(PH, publishedOnly:false)，否則這些課程幾乎全部Published=0會被濾光。
    // allPopulationsForGrandTotal：非null時代表這是最後一個分區頁籤，除了自己的「小計」外，
    // 還要加上跨區「合計」（南區+中北區加總）以及「去年同期／總計／分析」欄位標籤（比照115年第4週參考檔案的中北區頁籤）。
    // 「去年同期／總計／分析」的算法與資料來源（114學年度歷史資料）尚待與客戶確認，目前只保留版面，數值刻意留空。
    private static void BuildSheetPH(ISheet sheet,
        List<StudentPopulation> populations, List<Course> courses,
        int year, int week, string title,
        List<StudentPopulation> allPopulationsForGrandTotal = null, PhSummaryData summaryData = null) {

        sheet.CreateRow(0).CreateCell(0).SetCellValue(title);

        var r1 = sheet.CreateRow(1);
        var r2 = sheet.CreateRow(2);
        sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("分校");
        r1.CreateCell(1).SetCellValue("類型");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 1, 1)); } catch { }

        var deptGroups = GroupConsecutiveByDepartment(courses);

        // 表頭：Row 1 = 班系名稱（合併），Row 2 = 課程名稱，Row 3 保留給未來子欄位細分用
        int col = 2;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            foreach (var c in list) {
                r2.CreateCell(col).SetCellValue(c.Name);
                sheet.SetColumnWidth(col, 4 * 256);
                col++;
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            if (col - 1 > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
        }

        // 資料列：每校兩列（小=SubGroup+Personal、三=V3）。GroupByClassType/ApplicableClassType的課程依班別
        // 分別計算；其餘單一值課程（上週人數/與上週相比/新生/流失/個別指導合計/合作開班合計等）只寫在小列。
        int totalCols = 2 + courses.Count;
        var colTotals = new int[totalCols];

        int rowIdx = 4;
        foreach (var pop in populations) {
            var sgRow = sheet.CreateRow(rowIdx);
            var v3Row = sheet.CreateRow(rowIdx + 1);
            sgRow.CreateCell(0).SetCellValue(pop.School?.Name ?? "");
            sgRow.CreateCell(1).SetCellValue("小");
            v3Row.CreateCell(0).SetCellValue("");
            v3Row.CreateCell(1).SetCellValue("三");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 0, 0)); } catch { }

            col = 2;
            foreach (var c in courses) {
                bool splitByClassType = c.ApplicableClassType.HasValue || c.GroupByClassType;
                if (splitByClassType) {
                    int sg = pop.Items.Where(i => i.Class?.CourseId == c.Id &&
                        (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal)).Sum(i => i.Number);
                    int v3 = pop.Items.Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3).Sum(i => i.Number);
                    if (sg != 0) sgRow.CreateCell(col).SetCellValue(sg);
                    if (v3 != 0) v3Row.CreateCell(col).SetCellValue(v3);
                    colTotals[col] += sg + v3;
                }
                else {
                    int total = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                    if (total != 0) sgRow.CreateCell(col).SetCellValue(total);
                    colTotals[col] += total;
                }
                col++;
            }
            rowIdx += 2;
        }

        // 小計：這個分區自己跨分校的欄位加總（含IsSum合計/分析欄——差值型欄位加總後仍等於差值總和，數學上成立）
        var subtotalRow = sheet.CreateRow(rowIdx);
        subtotalRow.CreateCell(0).SetCellValue("小計");
        try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx, 0, 1)); } catch { }
        for (int c = 2; c < totalCols; c++)
            if (colTotals[c] != 0) subtotalRow.CreateCell(c).SetCellValue(colTotals[c]);
        rowIdx++;

        if (allPopulationsForGrandTotal != null) {
            var grandTotals = new int[totalCols];
            foreach (var pop in allPopulationsForGrandTotal) {
                int gCol = 2;
                foreach (var c in courses) {
                    grandTotals[gCol] += pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                    gCol++;
                }
            }

            var combinedRow = sheet.CreateRow(rowIdx);
            combinedRow.CreateCell(0).SetCellValue("合計");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx, 0, 1)); } catch { }
            for (int c = 2; c < totalCols; c++)
                if (grandTotals[c] != 0) combinedRow.CreateCell(c).SetCellValue(grandTotals[c]);
            rowIdx++;

            // 分區報表：資料列 col = 2 + 課程在 courses 的索引，每課程1欄
            var spanOf = new Dictionary<int, (int start, int end)>();
            for (int i = 0; i < courses.Count; i++) spanOf[courses[i].Id] = (2 + i, 2 + i);
            WritePhSummaryRows(sheet, ref rowIdx, spanOf, summaryData);
        }
    }

    // ── PH 總計區塊：去年同期／總計／分析 與 114年/115年 比較 ─────────────────────────────────
    // 比照客戶「全國人數表」中北區頁籤最下方（公式取自 2026 07(全國人數表第4週).xlsx）：
    //  - 總計 = 該區塊「合計」課程的全國加總（本週）
    //  - 去年同期 = 同一區塊在114學年度「相同週次」的全國加總（客戶原檔為手填，這裡改讀系統內114年資料）
    //  - 分析 = (總計 − 去年同期) ÷ 去年同期（去年同期為0時留白，原檔會顯示 #DIV/0!）
    //  - 英文總人數 = 國小+國中+高中(不含Elite)+個別指導+合作開班 各區塊總計相加；英+國 = 英文總人數 + 國語文
    // 區塊以 Course.Id 指定欄位範圍（需連續）；原檔的 Elite/SAT 欄(BB)獨立於高中區塊，且不計入英文總人數，
    // 但資料庫「英文高中人數合計」含 Elite，所以高中區塊要扣掉 Elite。
    public sealed class PhSummaryData {
        public Dictionary<int, int> PhThis = new(), PhLast = new();
        public int GeptThis, GeptLast, GeptOtherThis, GeptOtherLast;
        public int PsThis, PsLast, PsjThis, PsjLast, AsThis, AsLast;
    }

    private const int PhEliteCourseId = 17;
    private static readonly int[] PhPsjGradeTotalCourseIds = Enumerable.Range(562, 12).ToArray();
    private static readonly int[] PhAsGradeTotalCourseIds = Enumerable.Range(514, 12).ToArray();

    private static Dictionary<int, int> SumByCourse(IEnumerable<StudentPopulation> pops) =>
        pops.SelectMany(p => p.Items)
            .Where(i => i.Class?.CourseId != null)
            .GroupBy(i => i.Class.CourseId.Value)
            .ToDictionary(g => g.Key, g => g.Sum(i => i.Number));

    private static int SumOf(Dictionary<int, int> totals, IEnumerable<int> courseIds) =>
        courseIds.Sum(id => totals.TryGetValue(id, out var v) ? v : 0);

    private PhSummaryData LoadPhSummaryData(int year, int week, IList<int> schoolIds, List<StudentPopulation> phThisWeek) {
        var d = new PhSummaryData { PhThis = SumByCourse(phThisWeek) };
        d.PhLast = SumByCourse(LoadPopulations(StudentPopulationType.PH, year - 1, week, schoolIds));

        var geptThis = SumByCourse(LoadPopulations(StudentPopulationType.GEPT, year, week, schoolIds));
        var geptLast = SumByCourse(LoadPopulations(StudentPopulationType.GEPT, year - 1, week, schoolIds));
        var psThis = SumByCourse(LoadPopulations(StudentPopulationType.PS, year, week, schoolIds));
        var psLast = SumByCourse(LoadPopulations(StudentPopulationType.PS, year - 1, week, schoolIds));
        var psjThis = SumByCourse(LoadPopulations(StudentPopulationType.PSJ, year, week, schoolIds));
        var psjLast = SumByCourse(LoadPopulations(StudentPopulationType.PSJ, year - 1, week, schoolIds));
        var asThis = SumByCourse(LoadPopulations(StudentPopulationType.AfterSchool, year, week, schoolIds));
        var asLast = SumByCourse(LoadPopulations(StudentPopulationType.AfterSchool, year - 1, week, schoolIds));

        // 英檢=本週英檢總人數(88)；其他=GEPT其他班系合計(107)；ps=PS數學總人數(132)；
        // 百倍速=PSJ 12個年級本週總人數(562~573)加總；課輔=AS 12個年級本週總人數(514~525)加總
        d.GeptThis = SumOf(geptThis, new[] { 88 }); d.GeptLast = SumOf(geptLast, new[] { 88 });
        d.GeptOtherThis = SumOf(geptThis, new[] { 107 }); d.GeptOtherLast = SumOf(geptLast, new[] { 107 });
        d.PsThis = SumOf(psThis, new[] { 132 }); d.PsLast = SumOf(psLast, new[] { 132 });
        d.PsjThis = SumOf(psjThis, PhPsjGradeTotalCourseIds); d.PsjLast = SumOf(psjLast, PhPsjGradeTotalCourseIds);
        d.AsThis = SumOf(asThis, PhAsGradeTotalCourseIds); d.AsLast = SumOf(asLast, PhAsGradeTotalCourseIds);
        return d;
    }

    // spanOf：課程Id → 該課程在工作表上佔用的欄位範圍(起,迄)。分區報表每課程1欄；班級明細的一般課程會展開成多欄。
    private static void WritePhSummaryRows(ISheet sheet, ref int rowIdx, Dictionary<int, (int start, int end)> spanOf, PhSummaryData data) {
        data ??= new PhSummaryData();

        var wb = sheet.Workbook;
        var pctStyle = wb.CreateCellStyle();
        pctStyle.DataFormat = wb.CreateDataFormat().GetFormat("0%");
        pctStyle.Alignment = HorizontalAlignment.Center;
        var centerStyle = wb.CreateCellStyle();
        centerStyle.Alignment = HorizontalAlignment.Center;

        int startRow = rowIdx;
        int rowLast = startRow, rowThis = startRow + 1, rowPct = startRow + 2;
        var lastRow = sheet.CreateRow(rowLast); lastRow.CreateCell(0).SetCellValue("去年同期");
        var thisRow = sheet.CreateRow(rowThis); thisRow.CreateCell(0).SetCellValue("總計");
        var pctRow = sheet.CreateRow(rowPct); pctRow.CreateCell(0).SetCellValue("分析");
        foreach (var r in new[] { rowLast, rowThis, rowPct })
            try { sheet.AddMergedRegion(new CellRangeAddress(r, r, 0, 1)); } catch { }

        void Put(IRow row, int c1, int c2, double value, ICellStyle style = null) {
            var cell = row.CreateCell(c1); cell.SetCellValue(value);
            cell.CellStyle = style ?? centerStyle;
            if (c2 > c1) try { sheet.AddMergedRegion(new CellRangeAddress(row.RowNum, row.RowNum, c1, c2)); } catch { }
        }
        void Block(int[] ids, int totalThis, int totalLast) {
            var spans = ids.Where(spanOf.ContainsKey).Select(id => spanOf[id]).ToList();
            if (spans.Count == 0) return;
            int c1 = spans.Min(x => x.start), c2 = spans.Max(x => x.end);
            Put(lastRow, c1, c2, totalLast);
            Put(thisRow, c1, c2, totalThis);
            // 去年同期為0時留白（客戶原檔會顯示 #DIV/0!）
            if (totalLast != 0) Put(pctRow, c1, c2, (double)(totalThis - totalLast) / totalLast, pctStyle);
        }

        int T(int id) => data.PhThis.TryGetValue(id, out var v) ? v : 0;
        int L(int id) => data.PhLast.TryGetValue(id, out var v) ? v : 0;
        int[] R(int from, int to) => Enumerable.Range(from, to - from + 1).ToArray();

        // 國小/國中/Elite/高中(不含Elite)/個別指導(含總班數欄)/合作開班
        int primT = T(9), primL = L(9);
        int middleT = T(16), middleL = L(16);
        int eliteT = T(PhEliteCourseId), eliteL = L(PhEliteCourseId);
        int highT = T(21) - eliteT, highL = L(21) - eliteL;
        int personalT = T(27), personalL = L(27);
        int coopT = T(32), coopL = L(32);
        // 英文總人數：直接用已存的「本週英語文總人數」(33)，跟客戶原檔合計列一致（含Elite）；
        // 原本由各區塊加總（扣除Elite）會與客戶的英+國/總計對不上（114年第21週 2375 vs 2523）。
        int engT = T(33);
        int engL = L(33);
        int chiT = T(60), chiL = L(60);

        Block(R(1, 9), primT, primL);
        Block(R(10, 16), middleT, middleL);
        Block(new[] { PhEliteCourseId }, eliteT, eliteL);
        Block(R(18, 21), highT, highL);
        // 匯出欄位依「班系順序」排列：高中後面接「英文統計」(總班數22/本週33/上週34)，再接個別指導、合作開班、英文分析
        Block(new[] { 22, 33, 34 }, engT, engL);                 // 英文總人數（本週英語文總人數所在區塊）
        Block(R(23, 27), personalT, personalL);
        Block(R(28, 32), coopT, coopL);
        Block(R(39, 61), chiT, chiL);                            // 國語文班系～本週/上週國語文總人數
        Block(new[] { 66, 574, 67 }, engT + chiT, engL + chiL);   // 英+國 總人數
        // 114年／115年 比較區塊：每格橫跨5欄，比照原檔（ref 參數不能用在區域函式內，改用區域變數）
        int yr = rowPct + 2;
        string[] labels = { "英+國", "英檢", "百倍速", "ps", "課輔", "其他", "總計" };
        void YearBlock(string yearLabel, int[] values) {
            var h = sheet.CreateRow(yr); var v = sheet.CreateRow(yr + 1);
            var yl = h.CreateCell(2); yl.SetCellValue(yearLabel); yl.CellStyle = centerStyle;
            try { sheet.AddMergedRegion(new CellRangeAddress(yr, yr + 1, 2, 4)); } catch { }
            for (int k = 0; k < labels.Length; k++) {
                int c1 = 5 + k * 5, c2 = c1 + 4;
                var hc = h.CreateCell(c1); hc.SetCellValue(labels[k]); hc.CellStyle = centerStyle;
                var vc = v.CreateCell(c1); vc.SetCellValue(values[k]); vc.CellStyle = centerStyle;
                try { sheet.AddMergedRegion(new CellRangeAddress(yr, yr, c1, c2)); } catch { }
                try { sheet.AddMergedRegion(new CellRangeAddress(yr + 1, yr + 1, c1, c2)); } catch { }
            }
            yr += 2;
        }
        int[] Year(int engChi, int gept, int psj, int ps, int asv, int other) =>
            new[] { engChi, gept, psj, ps, asv, other, engChi + gept + psj + ps + asv + other };
        YearBlock("114年", Year(engL + chiL, data.GeptLast, data.PsjLast, data.PsLast, data.AsLast, data.GeptOtherLast));
        YearBlock("115年", Year(engT + chiT, data.GeptThis, data.PsjThis, data.PsThis, data.AsThis, data.GeptOtherThis));
        rowIdx = yr;
    }

    // ── PH（單一分校，每週一列）─────────────────────────────────────────────────
    // Row 0: 標題；Rows 1-3: col0=週次、col1=日期、col2=開班模式（小/三，團體班已廢除不再輸出）
    // col3+ 沿用 Course.Ordinal 全清單（含IsSum合計/分析欄，不排除），值直接讀已由AggregationEngine算好的Number，
    // 不用另外合成部門合計欄——IsSum課程本身已經在正確的Ordinal位置上。
    // Row 4+: 每週兩列（小=SubGroup+Personal、三=V3）；GroupByClassType/ApplicableClassType 的課程依班別分別計算，
    // 其餘課程（上週人數/與上週相比/新生/流失/個別指導合計/合作開班合計等）只有單一值，只寫在小列。

    private byte[] ExportPHBySchool(int year, int week, int schoolId) {
        var weeklyPopulations = LoadWeeklyPopulationsForSchool(StudentPopulationType.PH, year, week, schoolId);
        if (weeklyPopulations.Count == 0) return Array.Empty<byte>();

        var school = weeklyPopulations[0].School ?? _context.School.Find(schoolId);
        // publishedOnly:false — 這幾乎所有IsSum合計/分析課程在DB裡都是Published=0（原本的匯入相容匯出不需要它們），
        // 但這個「每週一列」格式就是要把它們一併呈現出來，不能用預設的Published過濾。
        var courses = LoadCourses(StudentPopulationType.PH, publishedOnly: false);

        var wb = new XSSFWorkbook();
        var sheet = wb.CreateSheet(school?.Name ?? "Sheet1");
        BuildSheetPHBySchool(sheet, weeklyPopulations, courses, school?.Name ?? "", week);

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // 依Course.Ordinal順序，只合併「連續」同一班系的課程；同一班系若在Ordinal上被其他班系的課程隔開，
    // 視為兩個獨立的區塊，各自成組（不會被拉回去跟前面同班系的區塊合併）。
    private static List<(CourseDepartment dept, List<Course> list)> GroupConsecutiveByDepartment(List<Course> courses) {
        var groups = new List<(CourseDepartment dept, List<Course> list)>();
        foreach (var c in courses) {
            var dept = DisplayDepartment(c, courses);
            if (groups.Count > 0 && groups[^1].dept?.Id == dept?.Id) {
                groups[^1].list.Add(c);
            }
            else {
                groups.Add((dept, new List<Course> { c }));
            }
        }
        return groups;
    }

    // 客戶10-27要求：PH「本週/上週 英語文(國語文)總人數」歸到後面的「英文分析/國語文分析」群組（排在「與上週相比」之前），
    // 只改匯出表頭分組，不動DB課程設定；欄位順序本來就相鄰，不需要重排。
    private static readonly Dictionary<int, int> PhStatToAnalysisCourse = new() { [33] = 35, [34] = 35, [60] = 62, [61] = 62 };

    private static CourseDepartment DisplayDepartment(Course c, List<Course> courses) {
        if (PhStatToAnalysisCourse.TryGetValue(c.Id, out var targetId)) {
            var target = courses.FirstOrDefault(x => x.Id == targetId);
            if (target?.Department != null) return target.Department;
        }
        return c.Department;
    }

    private static void BuildSheetPHBySchool(ISheet sheet,
        List<StudentPopulation> weeklyPopulations, List<Course> courses,
        string schoolName, int upToWeek) {

        string title = $"{schoolName}分校人數統計表 填表日期: {DateTime.Now.Year - 1911}年{DateTime.Now.Month}月{DateTime.Now.Day}日(第{upToWeek}週)";
        sheet.CreateRow(0).CreateCell(0).SetCellValue(title);

        var r1 = sheet.CreateRow(1);
        var r2 = sheet.CreateRow(2);
        sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("週次");
        r1.CreateCell(1).SetCellValue("日期");
        r1.CreateCell(2).SetCellValue("開班模式");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 1, 1)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 2, 2)); } catch { }

        // LoadCourses 已依 Department.Ordinal → Course.Ordinal 排序，同一班系的課程本來就會排在一起；
        // 用「連續相同班系才合併」而非單純GroupBy，是為了不去依賴這個排序前提——
        // 萬一日後排序規則改變導致同班系課程不再相鄰，也不會被誤拉回同一組、打亂欄位順序。
        var deptGroups = GroupConsecutiveByDepartment(courses);

        int col = 3;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            foreach (var c in list) {
                r2.CreateCell(col).SetCellValue(c.Name);
                sheet.SetColumnWidth(col, 4 * 256);
                col++;
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            if (col - 1 > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
        }

        // 資料列：每週兩列（小/三，無團）
        var dateStyle = sheet.Workbook.CreateCellStyle();
        dateStyle.DataFormat = sheet.Workbook.CreateDataFormat().GetFormat("yyyy/m/d");

        int rowIdx = 4;
        foreach (var pop in weeklyPopulations) {
            var sgRow = sheet.CreateRow(rowIdx);
            var v3Row = sheet.CreateRow(rowIdx + 1);
            sgRow.CreateCell(0).SetCellValue(pop.Week);
            var dateCell = sgRow.CreateCell(1);
            dateCell.SetCellValue(pop.WeekDate);
            dateCell.CellStyle = dateStyle;
            sgRow.CreateCell(2).SetCellValue("小");
            v3Row.CreateCell(2).SetCellValue("三");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 0, 0)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 1, 1)); } catch { }

            col = 3;
            foreach (var c in courses) {
                bool splitByClassType = c.ApplicableClassType.HasValue || c.GroupByClassType;
                if (splitByClassType) {
                    int sg = pop.Items.Where(i => i.Class?.CourseId == c.Id &&
                        (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal)).Sum(i => i.Number);
                    int v3 = pop.Items.Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3).Sum(i => i.Number);
                    if (sg != 0) sgRow.CreateCell(col).SetCellValue(sg);
                    if (v3 != 0) v3Row.CreateCell(col).SetCellValue(v3);
                }
                else {
                    int total = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                    if (total != 0) sgRow.CreateCell(col).SetCellValue(total);
                }
                col++;
            }
            rowIdx += 2;
        }

        sheet.SetColumnWidth(0, 6 * 256);
        sheet.SetColumnWidth(1, 10 * 256);
        sheet.SetColumnWidth(2, 6 * 256);
    }

    // ── GEPT ──────────────────────────────────────────────────────────────────
    // Row 0: 標題；Rows 1-3: 同 PH 但無「類型」欄；每校一列，每班系末加合計

    private static void BuildSheetGEPT(ISheet sheet,
        List<StudentPopulation> populations, List<Course> courses,
        int year, int week) {

        sheet.CreateRow(0).CreateCell(0).SetCellValue($"{year}年第{week}週英檢人數表");

        var r1 = sheet.CreateRow(1);
        var r2 = sheet.CreateRow(2);
        sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("分校");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }

        // 不排除 IsSum：這些是官方表格要看的統計/分析欄位（上週人數、與上週相比…），
        // 本來就該一併列出，只是不計入下面自己合成的「合計」欄，避免跟課程自身數字重複相加。
        var deptGroups = courses
            .GroupBy(c => c.Department.Id)
            .Select(g => (dept: g.First().Department, list: g.ToList()))
            .ToList();

        int col = 2;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            foreach (var c in list) {
                r2.CreateCell(col).SetCellValue(c.Name);
                sheet.SetColumnWidth(col, 4 * 256);
                col++;
            }
            // 班系本身已有「OO人數合計」(IsSum)課程時，自己合成的「合計」欄內容與它重複，不再輸出（客戶10-27要求）
            if (!list.Any(c => c.IsSum)) {
                r2.CreateCell(col).SetCellValue("合計");
                sheet.SetColumnWidth(col, 4 * 256);
                col++;
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            if (col - 1 > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
        }

        int totalColsGept = col;
        var grandTotals = new int[totalColsGept];

        int rowIdx = 4;
        // 依南區/中北區分組寫資料列，每區結束後補一列「OO小計」，最後再補一列「全國總計」
        // （比照115年第4週參考檔案「英檢」頁籤：南區小計/中北區小計/全國總計皆為單純加總，不涉及人工資料）。
        foreach (var (regionName, regionPopulations) in GroupByRegion(populations)) {
            var regionTotals = new int[totalColsGept];
            foreach (var pop in regionPopulations) {
                var row = sheet.CreateRow(rowIdx++);
                row.CreateCell(0).SetCellValue(pop.School?.Name ?? "");
                col = 2;
                foreach (var (dept, list) in deptGroups) {
                    int total = 0;
                    foreach (var c in list) {
                        int sum = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                        if (sum != 0) { row.CreateCell(col).SetCellValue(sum); if (!c.IsSum) total += sum; }
                        regionTotals[col] += sum;
                        col++;
                    }
                    if (!list.Any(c => c.IsSum)) {
                        if (total != 0) row.CreateCell(col).SetCellValue(total);
                        regionTotals[col] += total;
                        col++;
                    }
                }
            }

            var subtotalRow = sheet.CreateRow(rowIdx++);
            subtotalRow.CreateCell(0).SetCellValue($"{regionName}小計");
            for (int c = 2; c < totalColsGept; c++) {
                if (regionTotals[c] != 0) subtotalRow.CreateCell(c).SetCellValue(regionTotals[c]);
                grandTotals[c] += regionTotals[c];
            }
        }

        var grandTotalRow = sheet.CreateRow(rowIdx);
        grandTotalRow.CreateCell(0).SetCellValue("全國總計");
        for (int c = 2; c < totalColsGept; c++)
            if (grandTotals[c] != 0) grandTotalRow.CreateCell(c).SetCellValue(grandTotals[c]);
    }

    // ── PS ───────────────────────────────────────────────────────────────────
    // Row 0: 標題；Row 1: 欄名；Row 2+: 各校資料；最後一列「總計」

    // 分校管理有填「百世順序」的分校一定列出並依該順序排在前面。沒填的分校(例如岡山)各類型一起送出時，
    // 會留下沒有百世學生、只帶百倍速數字的百世人數表，匯出時不列出、也不計入總計。指定單一分校匯出時照原樣輸出。
    private static List<StudentPopulation> SelectPsPopulations(List<StudentPopulation> populations, IList<int> schoolIds) {
        int Rank(StudentPopulation p) => p.School?.OrdinalPS ?? int.MaxValue;
        bool HasPsStudents(StudentPopulation p) =>
            p.Items.Any(i => i.Class?.Course?.IsSum == false && i.Number > 0);

        bool singleSchool = schoolIds?.Count == 1;
        return populations
            .Where(p => singleSchool || p.School?.OrdinalPS != null || HasPsStudents(p))
            .OrderBy(Rank)   // OrderBy 為穩定排序，沒填順序的維持原排列
            .ToList();
    }

    // 客戶百世人數表右側的統計欄：固定順序與欄名（課程 Id → 原檔欄名）
    private static readonly (int CourseId, string Label)[] _psSummaryColumns = {
        (120, "數學國小人數"), (127, "數學國中人數"), (131, "數學高中人數"), (132, "數學總人數"),
        (133, "開班數"), (134, "平均"), (135, "PSJ人數"), (137, "PSJ去年同期"), (136, "數學班ps去年同期"),
        (138, "數學班上週人數"), (139, "PSJ上週人數"), (140, "ps新生"), (141, "ps流失"), (142, "本週變更"),
        (575, "累積新生詢問"), (144, "總計")
    };

    // 版面比照客戶「PS南區人數統計表」。班別欄只列有開班的年級，同年級多班依序編號(四特1、四特2)，
    // 系統沒有記錄班級屬於原檔哪一個子欄(P特/S特…)，所以各校人數一律由左往右填。
    private static void BuildSheetPS(ISheet sheet,
        List<StudentPopulation> populations, List<Course> courses,
        int year, int week) {

        List<int> ClassNumbers(StudentPopulation pop, Course course) => pop.Items
            .Where(i => i.Class?.CourseId == course.Id && i.Number > 0)
            .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id)
            .Select(i => i.Number).ToList();
        int Stored(StudentPopulation pop, int courseId) =>
            pop.Items.Where(i => i.Class?.CourseId == courseId).Sum(i => i.Number);

        var gradeColumns = courses.Where(c => !c.IsSum)
            .Select(c => (Course: c, Slots: populations.Count == 0 ? 0 : populations.Max(p => ClassNumbers(p, c).Count)))
            .Where(x => x.Slots > 0)
            .ToList();
        int summaryStart = 1 + gradeColumns.Sum(x => x.Slots);
        int ColumnOf(int courseId) => summaryStart + Array.FindIndex(_psSummaryColumns, x => x.CourseId == courseId);
        int lastCol = summaryStart + _psSummaryColumns.Length - 1;

        var center = sheet.Workbook.CreateCellStyle();
        center.Alignment = HorizontalAlignment.Center;
        center.VerticalAlignment = VerticalAlignment.Center;
        var decimals = sheet.Workbook.CreateCellStyle();
        decimals.CloneStyleFrom(center);
        decimals.DataFormat = sheet.Workbook.CreateDataFormat().GetFormat("0.00");
        var wrap = sheet.Workbook.CreateCellStyle();
        wrap.CloneStyleFrom(center);
        wrap.WrapText = true;

        void Merge(int row, int first, int last) {
            if (last > first) sheet.AddMergedRegion(new CellRangeAddress(row, row, first, last));
        }

        var regions = string.Join("、", populations.Select(p => p.School?.Region?.Name).Where(n => n != null).Distinct());
        var date = PsjReportSheets.WeekSaturday(populations) is { } filled
            ? $"{filled.Year - 1911}年{filled.Month}月{filled.Day}日" : "";
        var title = sheet.CreateRow(0).CreateCell(0);
        title.SetCellValue($"百世資優數學+PSJ {regions}分校人數一覽表 填表日期: {date} (第{week}週)");
        title.CellStyle = center;
        Merge(0, 0, lastCol);

        var header = sheet.CreateRow(1);
        void Header(int column, string text) {
            var cell = header.CreateCell(column);
            cell.SetCellValue(text);
            cell.CellStyle = wrap;
        }
        Header(0, "分校");
        int col = 1;
        foreach (var (course, slots) in gradeColumns)
            for (int i = 0; i < slots; i++)
                Header(col++, slots == 1 ? course.Name : $"{course.Name}{i + 1}");
        foreach (var (courseId, label) in _psSummaryColumns)
            Header(ColumnOf(courseId), label);

        void Put(IRow row, int column, double value, ICellStyle style = null) {
            var cell = row.CreateCell(column);
            cell.SetCellValue(value);
            cell.CellStyle = style ?? center;
        }

        int rowIdx = 2;
        foreach (var pop in populations) {
            var row = sheet.CreateRow(rowIdx++);
            row.CreateCell(0).SetCellValue(pop.School?.Name ?? "");
            col = 1;
            foreach (var (course, slots) in gradeColumns) {
                var numbers = ClassNumbers(pop, course);
                for (int i = 0; i < numbers.Count; i++) Put(row, col + i, numbers[i]);
                col += slots;
            }
            foreach (var (courseId, _) in _psSummaryColumns) {
                if (courseId == 134) {
                    // 存檔值是整數，原檔顯示兩位小數，所以用總人數/開班數呈現
                    int classes = Stored(pop, 133);
                    if (classes > 0) Put(row, ColumnOf(134), (double)Stored(pop, 132) / classes, decimals);
                }
                else if (pop.Items.Any(i => i.Class?.CourseId == courseId)) {
                    Put(row, ColumnOf(courseId), Stored(pop, courseId));
                }
            }
        }

        // 總計列：班別欄依班系合併成一格；右側比照原檔的 PS總計 / PSJ總計 / PS+PSJ總計
        var total = sheet.CreateRow(rowIdx);
        total.CreateCell(0).SetCellValue("總計");
        col = 1;
        foreach (var group in gradeColumns.GroupBy(x => x.Course.Department.Id)) {
            int width = group.Sum(x => x.Slots);
            Put(total, col, populations.Sum(p => group.Sum(x => ClassNumbers(p, x.Course).Sum())));
            Merge(rowIdx, col, col + width - 1);
            col += width;
        }

        void Label(int first, int last, string text) {
            var cell = total.CreateCell(first);
            cell.SetCellValue(text);
            cell.CellStyle = center;
            Merge(rowIdx, first, last);
        }
        void Sum(int first, int last, int value) {
            Put(total, first, value);
            Merge(rowIdx, first, last);
        }
        int ps = populations.Sum(p => Stored(p, 132));
        int psj = populations.Sum(p => Stored(p, 135));
        Label(ColumnOf(120), ColumnOf(131), "PS總計");
        Sum(ColumnOf(132), ColumnOf(133), ps);
        Label(ColumnOf(134), ColumnOf(135), "PSJ總計");
        Sum(ColumnOf(137), ColumnOf(136), psj);
        Label(ColumnOf(138), ColumnOf(142), "PS+PSJ總計");
        Sum(ColumnOf(575), ColumnOf(144), ps + psj);

        sheet.SetColumnWidth(0, 10 * 256);
        for (int c = 1; c <= lastCol; c++) sheet.SetColumnWidth(c, 7 * 256);
        header.HeightInPoints = 48;
        sheet.CreateFreezePane(1, 2);
    }

    // ── AS ───────────────────────────────────────────────────────────────────
    // 比照百瀚實際填報格式「百瀚全區課輔人數總表」：每校一個 Sheet。
    // Row 0: 標題；Row 1-3: 三層合併表頭；Row 4+: 12 個年級各一列 + 小計列
    // 週次/日期/總人數（單一合計值）合併整個資料區塊（含小計列）

    private static readonly (string OneOnOne, string Group, string Label)[] _asSubjectGroups = {
        ("EP", "EG", "英文班"),
        ("MP", "MG", "數學班"),
        ("SP", "SG", "理化班"),
    };

    private static void BuildSheetAS(XSSFWorkbook wb,
        List<StudentPopulation> populations, int year, int week) {

        foreach (var pop in populations) {
            string schoolName = pop.School?.Name ?? "";
            var sheet = wb.CreateSheet($"{year}{schoolName}");

            sheet.CreateRow(0).CreateCell(0).SetCellValue(
                $"{schoolName} 教室{year}學年度7-6月課輔班人數統計表(請於每週六下班回傳)");

            var r1 = sheet.CreateRow(1);
            var r2 = sheet.CreateRow(2);
            sheet.CreateRow(3);

            r1.CreateCell(0).SetCellValue("週次");
            r1.CreateCell(1).SetCellValue("日期");
            r1.CreateCell(2).SetCellValue("課程");
            r1.CreateCell(3).SetCellValue("安親課輔班");
            r2.CreateCell(2).SetCellValue("年級  班別");

            int col = 4;
            foreach (var (_, _, label) in _asSubjectGroups) {
                r1.CreateCell(col).SetCellValue(label);
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, col, col + 1)); } catch { }
                r2.CreateCell(col).SetCellValue("一對一");
                r2.CreateCell(col + 1).SetCellValue("團體班");
                col += 2;
            }
            int analysisCol = col;
            r1.CreateCell(analysisCol).SetCellValue("分析");
            try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, analysisCol, analysisCol + 3)); } catch { }
            r2.CreateCell(analysisCol).SetCellValue("新生");
            r2.CreateCell(analysisCol + 1).SetCellValue("流失");
            r2.CreateCell(analysisCol + 2).SetCellValue("上週比");
            r2.CreateCell(analysisCol + 3).SetCellValue("總人數");

            try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 1, 1)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 3, 3)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(2, 3, 2, 2)); } catch { }
            for (int c = 4; c < analysisCol + 4; c++) {
                try { sheet.AddMergedRegion(new CellRangeAddress(2, 3, c, c)); } catch { }
            }

            var dateStyle = wb.CreateCellStyle();
            dateStyle.DataFormat = wb.CreateDataFormat().GetFormat("yyyy/m/d");

            const int dataStart = 4;
            int tTotal = pop.Items.Where(i => i.Class?.CourseId == 258).Sum(i => i.Number);

            int sumAS = 0, sumN = 0, sumL = 0, sumW = 0;
            var sumSubj = new int[_asSubjectGroups.Length * 2];

            for (int gi = 0; gi < _gradeOrder.Length; gi++) {
                var row = sheet.CreateRow(dataStart + gi);
                row.CreateCell(2).SetCellValue(_gradeOrder[gi]);

                int asVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds["AS"][gi] && i.Class?.Type == AsColType("AS")).Sum(i => i.Number);
                if (asVal != 0) row.CreateCell(3).SetCellValue(asVal);
                sumAS += asVal;

                col = 4;
                for (int s = 0; s < _asSubjectGroups.Length; s++) {
                    var (oneCode, groupCode, _) = _asSubjectGroups[s];
                    int oneVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds[oneCode][gi] && i.Class?.Type == AsColType(oneCode)).Sum(i => i.Number);
                    int groupVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds[groupCode][gi] && i.Class?.Type == AsColType(groupCode)).Sum(i => i.Number);
                    if (oneVal != 0) row.CreateCell(col).SetCellValue(oneVal);
                    if (groupVal != 0) row.CreateCell(col + 1).SetCellValue(groupVal);
                    sumSubj[s * 2] += oneVal;
                    sumSubj[s * 2 + 1] += groupVal;
                    col += 2;
                }

                int nVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds["N"][gi] && i.Class?.Type == AsColType("N")).Sum(i => i.Number);
                int lVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds["L"][gi] && i.Class?.Type == AsColType("L")).Sum(i => i.Number);
                int wVal = pop.Items.Where(i => i.Class?.CourseId == _asCourseIds["W"][gi] && i.Class?.Type == AsColType("W")).Sum(i => i.Number);
                if (nVal != 0) row.CreateCell(analysisCol).SetCellValue(nVal);
                if (lVal != 0) row.CreateCell(analysisCol + 1).SetCellValue(lVal);
                if (wVal != 0) row.CreateCell(analysisCol + 2).SetCellValue(wVal);
                sumN += nVal; sumL += lVal; sumW += wVal;

                if (gi == 0) {
                    row.CreateCell(0).SetCellValue(week);
                    var dateCell = row.CreateCell(1);
                    dateCell.SetCellValue(pop.WeekDate);
                    dateCell.CellStyle = dateStyle;
                    if (tTotal != 0) row.CreateCell(analysisCol + 3).SetCellValue(tTotal);
                }
            }

            int subtotalRow = dataStart + _gradeOrder.Length;
            var subRow = sheet.CreateRow(subtotalRow);
            subRow.CreateCell(2).SetCellValue("小計");
            subRow.CreateCell(3).SetCellValue(sumAS);
            col = 4;
            for (int s = 0; s < _asSubjectGroups.Length; s++) {
                subRow.CreateCell(col).SetCellValue(sumSubj[s * 2]);
                subRow.CreateCell(col + 1).SetCellValue(sumSubj[s * 2 + 1]);
                col += 2;
            }
            subRow.CreateCell(analysisCol).SetCellValue(sumN);
            subRow.CreateCell(analysisCol + 1).SetCellValue(sumL);
            subRow.CreateCell(analysisCol + 2).SetCellValue(sumW);

            try { sheet.AddMergedRegion(new CellRangeAddress(dataStart, subtotalRow, 0, 0)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(dataStart, subtotalRow, 1, 1)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(dataStart, subtotalRow, analysisCol + 3, analysisCol + 3)); } catch { }

            sheet.SetColumnWidth(0, 6 * 256);
            sheet.SetColumnWidth(1, 10 * 256);
            sheet.SetColumnWidth(2, 8 * 256);
        }
    }

    // ── 共用 helper ───────────────────────────────────────────────────────────

    // 依 School.Region.Name 分組，維持組內原有排序（LoadPopulations 已依 Region.Ordinal, School.Ordinal 排序）
    // 查無 Region 的分校統一歸入「未分區」，永遠排在最後
    private static List<(string RegionName, List<StudentPopulation> Populations)> GroupByRegion(
        List<StudentPopulation> populations) {

        var withRegion = populations.Where(p => p.School?.Region != null).ToList();
        var withoutRegion = populations.Where(p => p.School?.Region == null).ToList();

        var groups = withRegion
            .GroupBy(p => (Name: p.School.Region.Name, Ordinal: p.School.Region.Ordinal))
            .OrderBy(g => g.Key.Ordinal)
            .Select(g => (RegionName: g.Key.Name, Populations: g.ToList()))
            .ToList();

        if (withoutRegion.Count > 0)
            groups.Add(("未分區", withoutRegion));

        return groups;
    }

    // ── 資料查詢 ──────────────────────────────────────────────────────────────

    private List<StudentPopulation> LoadPopulations(StudentPopulationType type,
        int year, int week, IList<int> schoolIds) {

        var query = _context.StudentPopulation
            .Include(sp => sp.School).ThenInclude(s => s.Region)
            .Include(sp => sp.Items)
                .ThenInclude(i => i.Class)
                    .ThenInclude(c => c.Course)
                        .ThenInclude(c => c.Department)
            .Where(sp => sp.Year == year && sp.Week == week && sp.Type == type);

        if (schoolIds?.Count > 0)
            query = query.Where(sp => schoolIds.Contains(sp.SchoolId ?? 0));

        return OrderForReport(query.ToList(), type);
    }

    private List<StudentPopulation> LoadPsjHistory(int year, int week, IList<int> schoolIds) {
        var query = _context.StudentPopulation
            .Include(sp => sp.School).ThenInclude(s => s.Region)
            .Include(sp => sp.Items).ThenInclude(i => i.Class)
            .Where(sp => sp.Year == year && sp.Week <= week && sp.Type == StudentPopulationType.PSJ);

        if (schoolIds?.Count > 0)
            query = query.Where(sp => schoolIds.Contains(sp.SchoolId ?? 0));

        return OrderForReport(query.AsSplitQuery().ToList(), StudentPopulationType.PSJ);
    }

    // 分校順序：先依分區(未分區排最後)，區內依分校管理設定的「該報表順序」，留空沿用百瀚順序(Ordinal)。
    private static List<StudentPopulation> OrderForReport(List<StudentPopulation> populations, StudentPopulationType type) {
        int? ReportOrdinal(School school) => type switch {
            StudentPopulationType.GEPT => school?.OrdinalGEPT,
            StudentPopulationType.PSJ => school?.OrdinalPSJ,
            StudentPopulationType.PS => school?.OrdinalPS,
            StudentPopulationType.AfterSchool => school?.OrdinalAfterSchool,
            _ => null
        };

        return populations
            .OrderBy(p => p.School?.Region?.Ordinal ?? int.MaxValue)
            .ThenBy(p => ReportOrdinal(p.School) ?? p.School?.Ordinal ?? int.MaxValue)
            .ThenBy(p => p.School?.Ordinal ?? int.MaxValue)
            .ToList();
    }

    // 給非管理員（或admin指定單一分校）匯出用：同一分校橫跨整學年至今累積的週次，依週次升冪排序
    private List<StudentPopulation> LoadWeeklyPopulationsForSchool(
        StudentPopulationType type, int year, int upToWeek, int schoolId) {

        return _context.StudentPopulation
            .Include(sp => sp.School)
            .Include(sp => sp.Items)
                .ThenInclude(i => i.Class)
                    .ThenInclude(c => c.Course)
                        .ThenInclude(c => c.Department)
            .Where(sp => sp.Year == year && sp.Week <= upToWeek && sp.Type == type && sp.SchoolId == schoolId)
            .OrderBy(sp => sp.Week)
            .ToList();
    }

    // publishedOnly=true（既有匯出用）：只取Published的原始可填欄位，跟匯入格式保持相容。
    // 分校週次列匯出需要完整還原畫面上所有IsSum合計/分析欄位，但這些課程在DB裡幾乎全部Published=0，
    // 所以改用publishedOnly:false取得全部課程（含IsSum、含未Published）。
    private List<Course> LoadCourses(StudentPopulationType type, bool publishedOnly = true) =>
        _context.Course
            .Include(c => c.Department)
            .Where(c => c.Type == type && (!publishedOnly || c.Published))
            .OrderBy(c => c.Department.Ordinal)
            .ThenBy(c => c.Ordinal)
            .ToList();

    // ── PH 班級明細 ───────────────────────────────────────────────────────────
    // 格式：每校 2 列（小班 / 三人班），每課程展開為 N 個子欄位（1班、2班…）

    private static string GetOrdinalLabel(int zeroIdx) => $"{zeroIdx + 1}班";

    public byte[] ExportPHDetail(int year, int week, IList<int> schoolIds = null) {
        // 單一分校：改成「每週一列」明細格式，比照 ExportPHBySchool 的作法
        if (schoolIds?.Count == 1) {
            return ExportPHDetailBySchool(year, week, schoolIds[0]);
        }

        var populations = LoadPopulations(StudentPopulationType.PH, year, week, schoolIds);
        if (populations.Count == 0) return Array.Empty<byte>();

        // publishedOnly:false —— 班級明細比照本校/全區報表，也要帶出IsSum合計/分析統計欄位
        // （各班系合計、總班數、上週人數、與上週相比、去年同期比、新生/流失等），這些課程幾乎全部Published=0。
        var courses = LoadCourses(StudentPopulationType.PH, publishedOnly: false);
        var nonSumCourses = courses.Where(c => !c.IsSum).ToList();

        // 計算各 courseId 的全區最大班數（小班（含個別指導 Personal）與 V3 取其中較大值），只對非合計課程展開子欄位
        var maxSlots = new Dictionary<int, int>();
        foreach (var pop in populations) {
            foreach (var courseId in nonSumCourses.Select(c => c.Id)) {
                int sg = pop.Items.Count(i => i.Class?.CourseId == courseId &&
                    (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal));
                int v3 = pop.Items.Count(i => i.Class?.CourseId == courseId && i.Class?.Type == ClassType.V3);
                int mx = Math.Max(sg, v3);
                if (!maxSlots.TryGetValue(courseId, out int ex) || mx > ex)
                    maxSlots[courseId] = mx;
            }
        }

        // 顯示欄位：有實際班級資料的一般課程（展開子欄位）＋ 全部IsSum合計/分析統計課程（單一欄位，跟本校/全區報表一致）
        var displayCourses = courses
            .Where(c => c.IsSum || (maxSlots.TryGetValue(c.Id, out int s) && s > 0))
            .ToList();
        var deptGroups = GroupConsecutiveByDepartment(displayCourses);

        int fixedCols = 2;
        int totalCols = fixedCols + displayCourses.Sum(c => c.IsSum ? 1 : maxSlots[c.Id]);

        // 分校已依南區/北區分組，一區一個Sheet；表頭欄位（班系/課程/子欄位）沿用全體分校的共同版面，
        // 確保各Sheet欄位一致，方便跨Sheet比對。
        var wb = new XSSFWorkbook();
        var regionGroups = GroupByRegion(populations);
        var summaryData = LoadPhSummaryData(year, week, schoolIds, populations);
        for (int i = 0; i < regionGroups.Count; i++) {
            var (regionName, regionPopulations) = regionGroups[i];
            var sheet = wb.CreateSheet(regionName);
            bool isLastRegion = i == regionGroups.Count - 1;
            BuildSheetPHDetail(sheet, regionPopulations, deptGroups, maxSlots, fixedCols, totalCols,
                $"{year}年第{week}週百瀚人數表（班級明細）{regionName}",
                isLastRegion ? populations : null, isLastRegion ? summaryData : null);
        }

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // allPopulationsForGrandTotal：非null時代表這是最後一個分區頁籤，比照 BuildSheetPH 加上跨區「合計」列
    // 及「去年同期／總計／分析」列與114年/115年比較區塊（算法同 BuildSheetPH，見 WritePhSummaryRows）。
    // 「合計」列只加總IsSum欄位（各班系合計/統計欄，語意上可以跨區相加）；非IsSum的班級展開欄位（第1班/
    // 第2班…）不同分區代表不同實體班級，跨區加總沒有意義，維持留空。
    private static void BuildSheetPHDetail(ISheet sheet, List<StudentPopulation> populations,
        List<(CourseDepartment dept, List<Course> list)> deptGroups, Dictionary<int, int> maxSlots,
        int fixedCols, int totalCols, string title,
        List<StudentPopulation> allPopulationsForGrandTotal = null, PhSummaryData summaryData = null) {

        // Row 0: 標題
        sheet.CreateRow(0).CreateCell(0).SetCellValue(title);
        try { sheet.AddMergedRegion(new CellRangeAddress(0, 0, 0, totalCols - 1)); } catch { }

        var r1 = sheet.CreateRow(1);
        sheet.CreateRow(2);
        var r3 = sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("分校");
        r1.CreateCell(1).SetCellValue("班型");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 1, 1)); } catch { }

        // Rows 1-3: 班系 → 課程 → 子欄位（一般課程展開甲/乙班；IsSum合計/分析課程只佔一欄，標籤放row2、row3留空）
        int col = fixedCols;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            var row2 = sheet.GetRow(2) ?? sheet.CreateRow(2);
            foreach (var c in list) {
                if (c.IsSum) {
                    row2.CreateCell(col).SetCellValue(c.Name);
                    col++;
                }
                else {
                    int slots = maxSlots[c.Id];
                    row2.CreateCell(col).SetCellValue(c.Name);
                    if (slots > 1)
                        try { sheet.AddMergedRegion(new CellRangeAddress(2, 2, col, col + slots - 1)); } catch { }
                    for (int si = 0; si < slots; si++)
                        r3.CreateCell(col + si).SetCellValue(GetOrdinalLabel(si));
                    col += slots;
                }
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            if (col - 1 > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
        }

        // Row 4+: 每校 2 列（小班 / 三人班）
        var colTotals = new int[totalCols];
        int rowIdx = 4;
        foreach (var pop in populations) {
            var sgRow = sheet.CreateRow(rowIdx);
            var v3Row = sheet.CreateRow(rowIdx + 1);
            sgRow.CreateCell(0).SetCellValue(pop.School?.Name ?? "");
            sgRow.CreateCell(1).SetCellValue("小班");
            v3Row.CreateCell(1).SetCellValue("三人班");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 0, 0)); } catch { }

            col = fixedCols;
            foreach (var (_, list) in deptGroups) {
                foreach (var c in list) {
                    if (c.IsSum) {
                        bool splitByClassType = c.ApplicableClassType.HasValue || c.GroupByClassType;
                        if (splitByClassType) {
                            int sg = pop.Items.Where(i => i.Class?.CourseId == c.Id &&
                                (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal)).Sum(i => i.Number);
                            int v3 = pop.Items.Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3).Sum(i => i.Number);
                            if (sg != 0) sgRow.CreateCell(col).SetCellValue(sg);
                            if (v3 != 0) v3Row.CreateCell(col).SetCellValue(v3);
                            colTotals[col] += sg + v3;
                        }
                        else {
                            int total = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                            if (total != 0) sgRow.CreateCell(col).SetCellValue(total);
                            colTotals[col] += total;
                        }
                        col++;
                    }
                    else {
                        int slots = maxSlots[c.Id];
                        var sgItems = pop.Items
                            .Where(i => i.Class?.CourseId == c.Id &&
                                (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal))
                            .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                        var v3Items = pop.Items
                            .Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3)
                            .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                        for (int si = 0; si < slots; si++) {
                            if (si < sgItems.Count && sgItems[si].Number > 0) {
                                sgRow.CreateCell(col + si).SetCellValue(sgItems[si].Number);
                                colTotals[col + si] += sgItems[si].Number;
                            }
                            if (si < v3Items.Count && v3Items[si].Number > 0) {
                                v3Row.CreateCell(col + si).SetCellValue(v3Items[si].Number);
                                colTotals[col + si] += v3Items[si].Number;
                            }
                        }
                        col += slots;
                    }
                }
            }
            rowIdx += 2;
        }

        // 小計：這個分區(Sheet)自己跨分校的欄位加總
        var subtotalRow = sheet.CreateRow(rowIdx);
        subtotalRow.CreateCell(0).SetCellValue("小計");
        try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx, 0, 1)); } catch { }
        for (int c = fixedCols; c < totalCols; c++)
            if (colTotals[c] != 0) subtotalRow.CreateCell(c).SetCellValue(colTotals[c]);
        rowIdx++;

        if (allPopulationsForGrandTotal != null) {
            var grandTotals = new int[totalCols];
            foreach (var pop in allPopulationsForGrandTotal) {
                int gCol = fixedCols;
                foreach (var (_, list) in deptGroups) {
                    foreach (var c in list) {
                        if (c.IsSum) {
                            grandTotals[gCol] += pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                            gCol++;
                        }
                        else {
                            gCol += maxSlots[c.Id];
                        }
                    }
                }
            }

            var combinedRow = sheet.CreateRow(rowIdx);
            combinedRow.CreateCell(0).SetCellValue("合計");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx, 0, 1)); } catch { }
            for (int c = fixedCols; c < totalCols; c++)
                if (grandTotals[c] != 0) combinedRow.CreateCell(c).SetCellValue(grandTotals[c]);
            rowIdx++;

            // 明細：IsSum課程1欄、一般課程依最大班數展開成多欄，區塊範圍取該課程佔用的欄位起迄
            var spanOf = new Dictionary<int, (int start, int end)>();
            int sCol = fixedCols;
            foreach (var (_, list) in deptGroups) {
                foreach (var c in list) {
                    int width = c.IsSum ? 1 : maxSlots[c.Id];
                    spanOf[c.Id] = (sCol, sCol + width - 1);
                    sCol += width;
                }
            }
            WritePhSummaryRows(sheet, ref rowIdx, spanOf, summaryData);
        }

        sheet.SetColumnWidth(0, 20 * 256);
        sheet.SetColumnWidth(1, 9 * 256);
        for (int c = fixedCols; c < totalCols; c++)
            sheet.SetColumnWidth(c, 7 * 256);
    }

    // ── 班級明細（無班別列）──────────────────────────────────────────────────

    // 拿掉第4列(index 3)的班別表頭(1班、2班…)，下方各列與合併儲存格往上移一列；
    // 百世明細的班系「合計」標籤原本也在這一列，移到課程列。
    public static byte[] RemoveClassHeaderRow(byte[] xlsx) {
        const int classRow = 3;
        var wb = new XSSFWorkbook(new MemoryStream(xlsx));
        for (int s = 0; s < wb.NumberOfSheets; s++) {
            var sheet = wb.GetSheetAt(s);
            var header = sheet.GetRow(classRow);
            if (header != null) {
                var courseRow = sheet.GetRow(classRow - 1) ?? sheet.CreateRow(classRow - 1);
                foreach (var cell in header.Cells.Where(c => c.ToString() == "合計"))
                    (courseRow.GetCell(cell.ColumnIndex) ?? courseRow.CreateCell(cell.ColumnIndex)).SetCellValue("合計");
            }

            var merged = sheet.MergedRegions.ToList();
            for (int i = sheet.NumMergedRegions - 1; i >= 0; i--) sheet.RemoveMergedRegion(i);

            if (header != null) sheet.RemoveRow(header);
            if (sheet.LastRowNum > classRow) sheet.ShiftRows(classRow + 1, sheet.LastRowNum, -1);

            foreach (var m in merged) {
                if (m.FirstRow == classRow && m.LastRow == classRow) continue;
                int first = m.FirstRow > classRow ? m.FirstRow - 1 : m.FirstRow;
                int last = m.LastRow >= classRow ? m.LastRow - 1 : m.LastRow;
                if (first == last && m.FirstColumn == m.LastColumn) continue;
                sheet.AddMergedRegion(new CellRangeAddress(first, last, m.FirstColumn, m.LastColumn));
            }
        }

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // ── PS 班級明細 ───────────────────────────────────────────────────────────
    // 格式：每校 1 列（PS 只有 ClassType.General，無小班/三人班區分）；
    // 跟 PH 明細不同的地方——PS 各校打的班名不一樣，欄位表頭沿用通用序號「第N班」，
    // 儲存格只放人數（純數字），不放班名。

    public byte[] ExportPSDetail(int year, int week, IList<int> schoolIds = null) {
        var populations = SelectPsPopulations(LoadPopulations(StudentPopulationType.PS, year, week, schoolIds), schoolIds);
        if (populations.Count == 0) return Array.Empty<byte>();

        var courses = LoadCourses(StudentPopulationType.PS);
        var nonSumCourses = courses.Where(c => !c.IsSum).ToList();

        // 計算各 courseId 的全區最大班數
        var maxSlots = new Dictionary<int, int>();
        foreach (var pop in populations) {
            foreach (var courseId in nonSumCourses.Select(c => c.Id)) {
                int cnt = pop.Items.Count(i => i.Class?.CourseId == courseId);
                if (!maxSlots.TryGetValue(courseId, out int ex) || cnt > ex)
                    maxSlots[courseId] = cnt;
            }
        }

        // 只保留有資料的課程欄
        var activeCourses = nonSumCourses.Where(c => maxSlots.TryGetValue(c.Id, out int s) && s > 0).ToList();
        var deptGroups = activeCourses
            .GroupBy(c => c.Department.Id)
            .Select(g => (dept: g.First().Department, list: g.ToList()))
            .ToList();

        int fixedCols = 1;
        int totalCols = fixedCols + activeCourses.Sum(c => maxSlots[c.Id]) + deptGroups.Count;

        var wb    = new XSSFWorkbook();
        var sheet = wb.CreateSheet("Sheet1");

        sheet.CreateRow(0).CreateCell(0).SetCellValue($"{year}年第{week}週百世人數表（班級明細）");
        try { sheet.AddMergedRegion(new CellRangeAddress(0, 0, 0, totalCols - 1)); } catch { }

        var r1 = sheet.CreateRow(1);
        sheet.CreateRow(2);
        var r3 = sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("分校");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }

        // Rows 1-3: 班系 → 課程 → 子欄位（序號表頭）
        int col = fixedCols;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            foreach (var c in list) {
                int slots = maxSlots[c.Id];
                var row2 = sheet.GetRow(2) ?? sheet.CreateRow(2);
                row2.CreateCell(col).SetCellValue(c.Name);
                if (slots > 1)
                    try { sheet.AddMergedRegion(new CellRangeAddress(2, 2, col, col + slots - 1)); } catch { }
                for (int si = 0; si < slots; si++)
                    r3.CreateCell(col + si).SetCellValue($"第{si + 1}班");
                col += slots;
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            int deptEnd = col;
            if (deptEnd > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, deptEnd)); } catch { }
            r3.CreateCell(col).SetCellValue("合計");
            col++;
        }

        // Row 4+: 每校 1 列
        int rowIdx = 4;
        foreach (var pop in populations) {
            var row = sheet.CreateRow(rowIdx);
            row.CreateCell(0).SetCellValue(pop.School?.Name ?? "");

            col = fixedCols;
            foreach (var (_, list) in deptGroups) {
                int deptTotal = 0;
                foreach (var c in list) {
                    int slots = maxSlots[c.Id];
                    var items = pop.Items
                        .Where(i => i.Class?.CourseId == c.Id)
                        .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                    for (int si = 0; si < slots; si++) {
                        if (si < items.Count && items[si].Number > 0) {
                            row.CreateCell(col + si).SetCellValue(items[si].Number);
                            deptTotal += items[si].Number;
                        }
                    }
                    col += slots;
                }
                if (deptTotal != 0) row.CreateCell(col).SetCellValue(deptTotal);
                col++;
            }
            rowIdx++;
        }

        sheet.SetColumnWidth(0, 20 * 256);
        for (int c = fixedCols; c < totalCols; c++)
            sheet.SetColumnWidth(c, 10 * 256);

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // ── GEPT 班級明細 ─────────────────────────────────────────────────────────
    // 格式：每校 1 列（英檢只有 ClassType.General）；非合計課程依最大班數展開「第N班」，
    // IsSum 合計/分析欄單一欄位（讀已存值，不重算），依南區/中北區分頁籤。

    public byte[] ExportGEPTDetail(int year, int week, IList<int> schoolIds = null) {
        var populations = LoadPopulations(StudentPopulationType.GEPT, year, week, schoolIds);
        if (populations.Count == 0) return Array.Empty<byte>();

        var courses = LoadCourses(StudentPopulationType.GEPT, publishedOnly: false);

        var wb = new XSSFWorkbook();
        foreach (var (regionName, regionPopulations) in GroupByRegion(populations)) {
            // 各分區自己計算最大班數與顯示欄位：北區沒有開兩班的分校就不顯示「2班」欄
            var maxSlots = new Dictionary<int, int>();
            foreach (var pop in regionPopulations) {
                foreach (var c in courses.Where(c => !c.IsSum)) {
                    int cnt = pop.Items.Count(i => i.Class?.CourseId == c.Id);
                    if (!maxSlots.TryGetValue(c.Id, out int ex) || cnt > ex) maxSlots[c.Id] = cnt;
                }
            }
            var displayCourses = courses
                .Where(c => c.IsSum || (maxSlots.TryGetValue(c.Id, out int s) && s > 0))
                .ToList();
            var deptGroups = GroupConsecutiveByDepartment(displayCourses);
            int fixedCols = 1;
            int totalCols = fixedCols + displayCourses.Sum(c => c.IsSum ? 1 : maxSlots[c.Id]);

            var sheet = wb.CreateSheet(regionName);
            sheet.CreateRow(0).CreateCell(0).SetCellValue($"{year}年第{week}週英檢人數表（班級明細）{regionName}");
            try { sheet.AddMergedRegion(new CellRangeAddress(0, 0, 0, totalCols - 1)); } catch { }

            var r1 = sheet.CreateRow(1);
            var r2 = sheet.CreateRow(2);
            var r3 = sheet.CreateRow(3);
            r1.CreateCell(0).SetCellValue("分校");
            try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }

            int col = fixedCols;
            foreach (var (dept, list) in deptGroups) {
                int deptStart = col;
                foreach (var c in list) {
                    r2.CreateCell(col).SetCellValue(c.Name);
                    if (c.IsSum) { col++; continue; }
                    int slots = maxSlots[c.Id];
                    if (slots > 1)
                        try { sheet.AddMergedRegion(new CellRangeAddress(2, 2, col, col + slots - 1)); } catch { }
                    for (int si = 0; si < slots; si++)
                        r3.CreateCell(col + si).SetCellValue(GetOrdinalLabel(si));
                    col += slots;
                }
                r1.CreateCell(deptStart).SetCellValue(dept.Name);
                if (col - 1 > deptStart)
                    try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
            }

            var colTotals = new int[totalCols];
            int rowIdx = 4;
            foreach (var pop in regionPopulations) {
                var row = sheet.CreateRow(rowIdx++);
                row.CreateCell(0).SetCellValue(pop.School?.Name ?? "");
                col = fixedCols;
                foreach (var (_, list) in deptGroups) {
                    foreach (var c in list) {
                        if (c.IsSum) {
                            int total = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                            if (total != 0) row.CreateCell(col).SetCellValue(total);
                            colTotals[col] += total;
                            col++;
                        }
                        else {
                            int slots = maxSlots[c.Id];
                            var items = pop.Items.Where(i => i.Class?.CourseId == c.Id)
                                .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                            for (int si = 0; si < slots; si++) {
                                if (si < items.Count && items[si].Number > 0) {
                                    row.CreateCell(col + si).SetCellValue(items[si].Number);
                                    colTotals[col + si] += items[si].Number;
                                }
                            }
                            col += slots;
                        }
                    }
                }
            }

            // 小計列：同一課程的「1班、2班…」欄合併成一格，顯示該課程各班加總（跟表頭課程名稱的合併範圍一致）
            var subtotal = sheet.CreateRow(rowIdx);
            subtotal.CreateCell(0).SetCellValue($"{regionName}小計");
            col = fixedCols;
            foreach (var (_, list) in deptGroups) {
                foreach (var c in list) {
                    int slots = c.IsSum ? 1 : maxSlots[c.Id];
                    int sum = 0;
                    for (int si = 0; si < slots; si++) sum += colTotals[col + si];
                    if (sum != 0) subtotal.CreateCell(col).SetCellValue(sum);
                    if (slots > 1)
                        try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx, col, col + slots - 1)); } catch { }
                    col += slots;
                }
            }

            sheet.SetColumnWidth(0, 20 * 256);
            for (int c = fixedCols; c < totalCols; c++) sheet.SetColumnWidth(c, 7 * 256);
        }

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    // ── PH 班級明細（單一分校，每週一列）─────────────────────────────────────────
    // 格式跟 ExportPHDetail 一致（每課程依實際班級數展開N個子欄位，不含IsSum欄），
    // 只是外層迴圈從「每分校2列」改成「每週2列」，前導欄比照 BuildSheetPHBySchool 改成「週次/日期/開班模式」三欄。

    private byte[] ExportPHDetailBySchool(int year, int week, int schoolId) {
        var weeklyPopulations = LoadWeeklyPopulationsForSchool(StudentPopulationType.PH, year, week, schoolId);
        if (weeklyPopulations.Count == 0) return Array.Empty<byte>();

        var school = weeklyPopulations[0].School ?? _context.School.Find(schoolId);
        // publishedOnly:false —— 班級明細比照本校/全區報表，也要帶出IsSum合計/分析統計欄位
        var courses = LoadCourses(StudentPopulationType.PH, publishedOnly: false);
        var nonSumCourses = courses.Where(c => !c.IsSum).ToList();

        // 計算該分校各courseId橫跨這些週次的最大班數（小班（含個別指導Personal）與V3取其中較大值），只對非合計課程展開子欄位
        var maxSlots = new Dictionary<int, int>();
        foreach (var pop in weeklyPopulations) {
            foreach (var courseId in nonSumCourses.Select(c => c.Id)) {
                int sg = pop.Items.Count(i => i.Class?.CourseId == courseId &&
                    (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal));
                int v3 = pop.Items.Count(i => i.Class?.CourseId == courseId && i.Class?.Type == ClassType.V3);
                int mx = Math.Max(sg, v3);
                if (!maxSlots.TryGetValue(courseId, out int ex) || mx > ex)
                    maxSlots[courseId] = mx;
            }
        }

        // 顯示欄位：有實際班級資料的一般課程（展開子欄位）＋ 全部IsSum合計/分析統計課程（單一欄位，跟本校/全區報表一致）
        var displayCourses = courses
            .Where(c => c.IsSum || (maxSlots.TryGetValue(c.Id, out int s) && s > 0))
            .ToList();
        var deptGroups = GroupConsecutiveByDepartment(displayCourses);

        int fixedCols = 3;
        int totalCols = fixedCols + displayCourses.Sum(c => c.IsSum ? 1 : maxSlots[c.Id]);

        var wb    = new XSSFWorkbook();
        var sheet = wb.CreateSheet(school?.Name ?? "Sheet1");

        string title = $"{school?.Name}分校人數統計表（班級明細） 填表日期: {DateTime.Now.Year - 1911}年{DateTime.Now.Month}月{DateTime.Now.Day}日(第{week}週)";
        sheet.CreateRow(0).CreateCell(0).SetCellValue(title);
        try { sheet.AddMergedRegion(new CellRangeAddress(0, 0, 0, totalCols - 1)); } catch { }

        var r1 = sheet.CreateRow(1);
        sheet.CreateRow(2);
        var r3 = sheet.CreateRow(3);
        r1.CreateCell(0).SetCellValue("週次");
        r1.CreateCell(1).SetCellValue("日期");
        r1.CreateCell(2).SetCellValue("開班模式");
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 1, 1)); } catch { }
        try { sheet.AddMergedRegion(new CellRangeAddress(1, 3, 2, 2)); } catch { }

        int col = fixedCols;
        foreach (var (dept, list) in deptGroups) {
            int deptStart = col;
            var row2 = sheet.GetRow(2) ?? sheet.CreateRow(2);
            foreach (var c in list) {
                if (c.IsSum) {
                    row2.CreateCell(col).SetCellValue(c.Name);
                    col++;
                }
                else {
                    int slots = maxSlots[c.Id];
                    row2.CreateCell(col).SetCellValue(c.Name);
                    if (slots > 1)
                        try { sheet.AddMergedRegion(new CellRangeAddress(2, 2, col, col + slots - 1)); } catch { }
                    for (int si = 0; si < slots; si++)
                        r3.CreateCell(col + si).SetCellValue(GetOrdinalLabel(si));
                    col += slots;
                }
            }
            r1.CreateCell(deptStart).SetCellValue(dept.Name);
            if (col - 1 > deptStart)
                try { sheet.AddMergedRegion(new CellRangeAddress(1, 1, deptStart, col - 1)); } catch { }
        }

        // Row 4+: 每週兩列（小班 / 三人班，無團）
        var dateStyle = sheet.Workbook.CreateCellStyle();
        dateStyle.DataFormat = sheet.Workbook.CreateDataFormat().GetFormat("yyyy/m/d");

        int rowIdx = 4;
        foreach (var pop in weeklyPopulations) {
            var sgRow = sheet.CreateRow(rowIdx);
            var v3Row = sheet.CreateRow(rowIdx + 1);
            sgRow.CreateCell(0).SetCellValue(pop.Week);
            var dateCell = sgRow.CreateCell(1);
            dateCell.SetCellValue(pop.WeekDate);
            dateCell.CellStyle = dateStyle;
            sgRow.CreateCell(2).SetCellValue("小班");
            v3Row.CreateCell(2).SetCellValue("三人班");
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 0, 0)); } catch { }
            try { sheet.AddMergedRegion(new CellRangeAddress(rowIdx, rowIdx + 1, 1, 1)); } catch { }

            col = fixedCols;
            foreach (var (_, list) in deptGroups) {
                foreach (var c in list) {
                    if (c.IsSum) {
                        bool splitByClassType = c.ApplicableClassType.HasValue || c.GroupByClassType;
                        if (splitByClassType) {
                            int sg = pop.Items.Where(i => i.Class?.CourseId == c.Id &&
                                (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal)).Sum(i => i.Number);
                            int v3 = pop.Items.Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3).Sum(i => i.Number);
                            if (sg != 0) sgRow.CreateCell(col).SetCellValue(sg);
                            if (v3 != 0) v3Row.CreateCell(col).SetCellValue(v3);
                        }
                        else {
                            int total = pop.Items.Where(i => i.Class?.CourseId == c.Id).Sum(i => i.Number);
                            if (total != 0) sgRow.CreateCell(col).SetCellValue(total);
                        }
                        col++;
                    }
                    else {
                        int slots = maxSlots[c.Id];
                        var sgItems = pop.Items
                            .Where(i => i.Class?.CourseId == c.Id &&
                                (i.Class?.Type == ClassType.SubGroup || i.Class?.Type == ClassType.Personal))
                            .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                        var v3Items = pop.Items
                            .Where(i => i.Class?.CourseId == c.Id && i.Class?.Type == ClassType.V3)
                            .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id).ToList();
                        for (int si = 0; si < slots; si++) {
                            if (si < sgItems.Count && sgItems[si].Number > 0)
                                sgRow.CreateCell(col + si).SetCellValue(sgItems[si].Number);
                            if (si < v3Items.Count && v3Items[si].Number > 0)
                                v3Row.CreateCell(col + si).SetCellValue(v3Items[si].Number);
                        }
                        col += slots;
                    }
                }
            }
            rowIdx += 2;
        }

        sheet.SetColumnWidth(0, 6 * 256);
        sheet.SetColumnWidth(1, 10 * 256);
        sheet.SetColumnWidth(2, 9 * 256);
        for (int c = fixedCols; c < totalCols; c++)
            sheet.SetColumnWidth(c, 7 * 256);

        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }
}
