using System.IO;
using System.Linq;
using NPOI.SS.UserModel;
using NPOI.SS.Util;
using NPOI.XSSF.UserModel;
using NUnit.Framework;
using PHStatistics.Portal.Services;

namespace PHStatistics.Portal.Test.Services;

// 班級明細的另一版：拿掉第4列的班別表頭(1班、2班…)，其餘內容與合併儲存格往上移一列。
[TestFixture]
public class ReportExportServiceNoClassRowTests {

    // 與班級明細相同的表頭形狀：第1列標題、第2列班系、第3列課程、第4列班別(百世的「合計」也在這列)
    private static byte[] Detail() {
        var wb = new XSSFWorkbook();
        var s = wb.CreateSheet("南區");
        s.CreateRow(0).CreateCell(0).SetCellValue("標題");
        var r1 = s.CreateRow(1); r1.CreateCell(0).SetCellValue("分校"); r1.CreateCell(1).SetCellValue("國小班");
        s.CreateRow(2).CreateCell(1).SetCellValue("四特");
        var r3 = s.CreateRow(3);
        r3.CreateCell(1).SetCellValue("1班"); r3.CreateCell(2).SetCellValue("第2班"); r3.CreateCell(3).SetCellValue("合計");
        var data = s.CreateRow(4); data.CreateCell(0).SetCellValue("中正"); data.CreateCell(1).SetCellValue(5);
        var sub = s.CreateRow(5); sub.CreateCell(0).SetCellValue("小計"); sub.CreateCell(1).SetCellValue(5);
        s.AddMergedRegion(new CellRangeAddress(0, 0, 0, 3));
        s.AddMergedRegion(new CellRangeAddress(1, 3, 0, 0));
        s.AddMergedRegion(new CellRangeAddress(1, 1, 1, 3));
        s.AddMergedRegion(new CellRangeAddress(2, 2, 1, 2));
        s.AddMergedRegion(new CellRangeAddress(5, 5, 1, 2));
        using var ms = new MemoryStream();
        wb.Write(ms);
        return ms.ToArray();
    }

    private static ISheet Result() =>
        new XSSFWorkbook(new MemoryStream(ReportExportService.RemoveClassHeaderRow(Detail()))).GetSheetAt(0);

    private static string Text(ISheet s, int row, int col) => s.GetRow(row)?.GetCell(col)?.ToString() ?? "";

    [Test]
    public void DataMovesUpAndClassLabelsDisappear() {
        var s = Result();

        Assert.That(Text(s, 2, 1), Is.EqualTo("四特"));
        Assert.That(Text(s, 3, 0), Is.EqualTo("中正"));
        Assert.That(Text(s, 4, 0), Is.EqualTo("小計"));
        Assert.That(s.LastRowNum, Is.EqualTo(4));
    }

    [Test]
    public void TotalColumnLabelMovesToCourseRow() =>
        Assert.That(Text(Result(), 2, 3), Is.EqualTo("合計"));

    [Test]
    public void MergedRegionsFollowTheirRows() =>
        Assert.That(Result().MergedRegions.Select(m => m.FormatAsString()),
            Is.EquivalentTo(new[] { "A1:D1", "A2:A3", "B2:D2", "B3:C3", "B5:C5" }));
}
