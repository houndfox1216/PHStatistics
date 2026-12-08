using System;
using System.Collections.Generic;
using System.Linq;
using NPOI.SS.UserModel;
using NPOI.SS.Util;
using NPOI.XSSF.UserModel;
using PHStatistics.Content;

namespace PHStatistics.Portal.Services;

/// <summary>
/// 百倍速匯出，版面比照客戶「百倍速數理暨自學教室人數統計表」：總表、北區、南區、總計四種分頁。
/// 每個區塊 = 12 個年級 + 小計。CKC 自立自學班已廢除，不列欄位。數值直接讀存檔值。
/// </summary>
public static class PsjReportSheets {

    private static readonly string[] _grades = { "一年級", "二年級", "三年級", "四年級", "五年級", "六年級", "國一", "國二", "國三", "高一", "高二", "高三" };

    // 各年級課程 Id = 起始值 + 年級索引
    private const int MathCourse = 145, ScienceCourse = 195, WeekDiffCourse = 526, NewCourse = 538, LostCourse = 550;

    private const int MinGroupSlots = 5;              // 原檔固定留「第一班～第五班」
    private const int BlockRows = 13;                 // 12 年級 + 小計
    private const int HeaderRows = 3;

    /// <param name="history">本學年第1週到本週的百倍速人數表，已依匯出的分校順序排好</param>
    public static void Build(XSSFWorkbook wb, IList<StudentPopulation> history, int year, int week) {
        var current = history.Where(p => p.Week == week).ToList();
        int slots = Math.Max(MinGroupSlots, history
            .SelectMany(p => Enumerable.Range(0, _grades.Length).Select(g => Groups(p, g).Count))
            .DefaultIfEmpty(0).Max());
        var styles = new Styles(wb);
        var date = DateText(current);

        // 總表：每週一個全區合計區塊，往下累加
        var summary = wb.CreateSheet("總表");
        WriteTitle(summary, styles, "百倍速數理暨自學教室人數統計總表", 0, Width(slots));
        WriteHeader(summary, styles, 1, 0, slots, "日期");
        int row = 1 + HeaderRows;
        foreach (var weekly in history.GroupBy(p => p.Week).OrderBy(g => g.Key)) {
            WriteBlock(summary, styles, row, 0, DateText(weekly.ToList()), Sum(weekly, slots), slots);
            row += BlockRows;
        }
        Finish(summary, slots, 1, 1 + HeaderRows);

        // 分區頁籤：原檔順序是北區在前、南區在後
        var regions = current
            .GroupBy(p => (Name: p.School?.Region?.Name ?? "未分區", Ordinal: p.School?.Region?.Ordinal ?? int.MaxValue))
            .OrderBy(g => g.Key.Name == "未分區" ? 2 : g.Key.Name.StartsWith("南") ? 1 : 0)
            .ThenBy(g => g.Key.Ordinal)
            .ToList();

        foreach (var region in regions) {
            var sheet = wb.CreateSheet(region.Key.Name);
            int columns = region.Key.Name.StartsWith("南") ? 2 : 1;   // 南區原檔是左右兩欄並排
            var blocks = region.Select(p => (Name: p.School?.Name ?? "", Data: Sum(new[] { p }, slots))).ToList();
            blocks.Add(("總計", Sum(region, slots)));
            int perColumn = (blocks.Count + columns - 1) / columns;

            WriteTitle(sheet, styles, $"百倍速數理暨自學教室人數統計表－{region.Key.Name}{date}", 0, Width(slots) * columns);
            for (int c = 0; c < columns; c++)
                WriteHeader(sheet, styles, 1, c * Width(slots), slots, "分校名");
            for (int i = 0; i < blocks.Count; i++)
                WriteBlock(sheet, styles, 1 + HeaderRows + (i % perColumn) * BlockRows, (i / perColumn) * Width(slots),
                    blocks[i].Name, blocks[i].Data, slots);
            Finish(sheet, slots, columns, 1 + HeaderRows);
        }

        var totals = wb.CreateSheet("總計");
        WriteHeader(totals, styles, 0, 0, slots, "分區");
        row = HeaderRows;
        // 原檔總計頁是南區在前，和分區頁籤的順序相反
        foreach (var region in regions.OrderBy(g => g.Key.Name.StartsWith("南") ? 0 : 1)) {
            WriteBlock(totals, styles, row, 0, $"{region.Key.Name}總計", Sum(region, slots), slots);
            row += BlockRows;
        }
        WriteBlock(totals, styles, row, 0, "全國總計", Sum(current, slots), slots);
        Finish(totals, slots, 1, HeaderRows);
    }

    // ── 資料 ────────────────────────────────────────────────────────────────

    /// <summary>一個區塊的數字：[年級, 欄]，欄 = 一對一、小組班×slots、理化一對一、理化小組班、新生、流失、上週比</summary>
    private static int[,] Sum(IEnumerable<StudentPopulation> populations, int slots) {
        var data = new int[_grades.Length, slots + 6];
        foreach (var pop in populations) {
            for (int g = 0; g < _grades.Length; g++) {
                data[g, 0] += Number(pop, MathCourse + g, ClassType.Personal);
                var groups = Groups(pop, g);
                for (int i = 0; i < groups.Count; i++) data[g, 1 + i] += groups[i];
                data[g, slots + 1] += Number(pop, ScienceCourse + g, ClassType.Personal);
                data[g, slots + 2] += Number(pop, ScienceCourse + g, ClassType.SubGroup);
                data[g, slots + 3] += Number(pop, NewCourse + g);
                data[g, slots + 4] += Number(pop, LostCourse + g);
                data[g, slots + 5] += Number(pop, WeekDiffCourse + g);
            }
        }
        return data;
    }

    private static int Number(StudentPopulation pop, int courseId, ClassType? type = null) =>
        pop.Items.Where(i => i.Class?.CourseId == courseId && (type == null || i.Class.Type == type)).Sum(i => i.Number);

    /// <summary>某年級各小組班的人數(0 人的班不佔欄位)</summary>
    private static List<int> Groups(StudentPopulation pop, int grade) => pop.Items
        .Where(i => i.Class?.CourseId == MathCourse + grade && i.Class.Type == ClassType.SubGroup && i.Number > 0)
        .OrderBy(i => i.Class.Ordinal).ThenBy(i => i.Class.Id)
        .Select(i => i.Number).ToList();

    /// <summary>該週週六(客戶原檔的填表日期)。個別人數表的週日期可能有誤，以多數分校的為準。</summary>
    public static DateTime? WeekSaturday(IEnumerable<StudentPopulation> populations) {
        var monday = populations.Where(p => p.WeekDate != default)
            .GroupBy(p => p.WeekDate.Date)
            .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key)
            .Select(g => (DateTime?)g.Key)
            .FirstOrDefault();
        return monday?.AddDays((DayOfWeek.Saturday - monday.Value.DayOfWeek + 7) % 7);
    }

    private static string DateText(IList<StudentPopulation> populations) =>
        WeekSaturday(populations) is { } date ? $"{date.Year - 1911}.{date.Month}.{date.Day}" : "";

    // ── 版面 ────────────────────────────────────────────────────────────────

    private static int Width(int slots) => slots + 9;   // 分校、年級、一對一、小組班×slots、理化2、分析4

    private sealed class Styles {
        public readonly ICellStyle Cell, Name, Title;

        public Styles(XSSFWorkbook wb) {
            Cell = Create(wb, border: true, size: 0);
            Name = Create(wb, border: true, size: 14);
            Title = Create(wb, border: false, size: 18);
        }

        private static ICellStyle Create(XSSFWorkbook wb, bool border, int size) {
            var style = wb.CreateCellStyle();
            style.Alignment = HorizontalAlignment.Center;
            style.VerticalAlignment = VerticalAlignment.Center;
            style.WrapText = true;
            if (border)
                style.BorderTop = style.BorderBottom = style.BorderLeft = style.BorderRight = BorderStyle.Thin;
            if (size > 0) {
                var font = wb.CreateFont();
                font.IsBold = true;
                font.FontHeightInPoints = size;
                style.SetFont(font);
            }
            return style;
        }
    }

    private static ICell CellAt(ISheet sheet, int row, int col) {
        var r = sheet.GetRow(row) ?? sheet.CreateRow(row);
        return r.GetCell(col) ?? r.CreateCell(col);
    }

    // 寫入合併區塊：區塊內每一格都套框線樣式，值放左上角
    private static ICell Area(ISheet sheet, ICellStyle style, int firstRow, int lastRow, int firstCol, int lastCol, string text = null) {
        for (int r = firstRow; r <= lastRow; r++)
            for (int c = firstCol; c <= lastCol; c++)
                CellAt(sheet, r, c).CellStyle = style;
        if (lastRow > firstRow || lastCol > firstCol)
            sheet.AddMergedRegion(new CellRangeAddress(firstRow, lastRow, firstCol, lastCol));
        var cell = CellAt(sheet, firstRow, firstCol);
        if (text != null) cell.SetCellValue(text);
        return cell;
    }

    private static void WriteTitle(ISheet sheet, Styles styles, string title, int row, int width) =>
        Area(sheet, styles.Title, row, row, 0, width - 1, title);

    private static void WriteHeader(ISheet sheet, Styles styles, int row, int col, int slots, string nameLabel) {
        var s = styles.Cell;
        int math = col + 2, science = math + slots + 1, analysis = science + 2;
        Area(sheet, s, row, row + 2, col, col, nameLabel);
        Area(sheet, s, row, row, col + 1, col + 1, "課程");
        Area(sheet, s, row + 1, row + 2, col + 1, col + 1, "年級班別");
        Area(sheet, s, row, row, math, math + slots, "數學班");
        Area(sheet, s, row + 1, row + 2, math, math, "一對一");
        Area(sheet, s, row + 1, row + 1, math + 1, math + slots, "小組班");
        for (int i = 0; i < slots; i++)
            Area(sheet, s, row + 2, row + 2, math + 1 + i, math + 1 + i, $"第{ChineseNumber(i + 1)}班");
        Area(sheet, s, row, row, science, science + 1, "理化班");
        Area(sheet, s, row + 1, row + 2, science, science, "一對一");
        Area(sheet, s, row + 1, row + 2, science + 1, science + 1, "小組班");
        Area(sheet, s, row, row, analysis, analysis + 3, "分析");
        var labels = new[] { "新生", "流失", "上週比", "(不含自立自學班)總人數" };
        for (int i = 0; i < labels.Length; i++)
            Area(sheet, s, row + 1, row + 2, analysis + i, analysis + i, labels[i]);
    }

    private static void WriteBlock(ISheet sheet, Styles styles, int row, int col, string name, int[,] data, int slots) {
        int columns = data.GetLength(1);                  // 不含分校、年級、總人數
        int totalCol = col + 2 + columns;
        var sums = new int[columns];
        Area(sheet, styles.Name, row, row + BlockRows - 1, col, col, name);

        for (int g = 0; g < _grades.Length; g++) {
            Area(sheet, styles.Cell, row + g, row + g, col + 1, col + 1, _grades[g]);
            for (int c = 0; c < columns; c++) {
                var cell = Area(sheet, styles.Cell, row + g, row + g, col + 2 + c, col + 2 + c);
                sums[c] += data[g, c];
                // 原檔人數為 0 時留白，只有「上週比」固定顯示數字
                if (data[g, c] != 0 || c == columns - 1) cell.SetCellValue(data[g, c]);
            }
        }

        int subtotalRow = row + _grades.Length;
        Area(sheet, styles.Cell, subtotalRow, subtotalRow, col + 1, col + 1, "小計");
        for (int c = 0; c < columns; c++)
            Area(sheet, styles.Cell, subtotalRow, subtotalRow, col + 2 + c, col + 2 + c).SetCellValue(sums[c]);

        // 總人數 = 數學(一對一+各小組班) + 理化(一對一+小組班)
        Area(sheet, styles.Name, row, row + BlockRows - 1, totalCol, totalCol).SetCellValue(sums.Take(slots + 3).Sum());
    }

    private static string ChineseNumber(int n) =>
        n <= 10 ? "一二三四五六七八九十".Substring(n - 1, 1) : n.ToString();

    private static void Finish(ISheet sheet, int slots, int columns, int freezeRows) {
        for (int c = 0; c < Width(slots) * columns; c++) {
            int offset = c % Width(slots);
            sheet.SetColumnWidth(c, (offset == 0 ? 12 : offset == Width(slots) - 1 ? 10 : 7) * 256);
        }
        sheet.CreateFreezePane(0, freezeRows);
    }
}
