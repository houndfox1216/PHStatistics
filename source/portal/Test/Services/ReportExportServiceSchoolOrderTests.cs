using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PHStatistics.Content;
using PHStatistics.Portal.Services;

namespace PHStatistics.Portal.Test.Services;

// 各報表的分校順序不同：先依分區，區內依該報表的順序欄，留空沿用百瀚順序(Ordinal)。
[TestFixture]
public class ReportExportServiceSchoolOrderTests {

    private static readonly Region South = new Region { Id = 1, Name = "南區", Ordinal = 1 };
    private static readonly Region North = new Region { Id = 2, Name = "中北區", Ordinal = 2 };

    private static StudentPopulation Pop(string name, int ordinal, Region region, int? psj = null) => new() {
        School = new School { Name = name, Ordinal = ordinal, Region = region, OrdinalPSJ = psj }
    };

    private static string[] Order(StudentPopulationType type) {
        var populations = new List<StudentPopulation> {
            Pop("X", 1, null),
            Pop("東湖", 21, North, psj: 3),
            Pop("南京", 19, North, psj: 1),
            Pop("瑞祥", 4, South),
            Pop("內湖", 25, North, psj: 2),
        };
        var method = typeof(ReportExportService).GetMethod("OrderForReport", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(method, Is.Not.Null, "OrderForReport 尚未實作");
        var result = (List<StudentPopulation>)method.Invoke(null, new object[] { populations, type });
        return result.Select(p => p.School.Name).ToArray();
    }

    [Test]
    public void PsjUsesPsjOrdinalWithinRegion() =>
        Assert.That(Order(StudentPopulationType.PSJ), Is.EqualTo(new[] { "瑞祥", "南京", "內湖", "東湖", "X" }));

    [Test]
    public void PhIgnoresOtherOrdinals() =>
        Assert.That(Order(StudentPopulationType.PH), Is.EqualTo(new[] { "瑞祥", "南京", "東湖", "內湖", "X" }));

    [Test]
    public void FallsBackToOrdinalWhenEmpty() =>
        Assert.That(Order(StudentPopulationType.GEPT), Is.EqualTo(new[] { "瑞祥", "南京", "東湖", "內湖", "X" }));
}
