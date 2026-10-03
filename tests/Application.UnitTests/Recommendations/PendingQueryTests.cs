using PricePred.Application.Recommendations;

namespace PricePred.Application.UnitTests.Recommendations;

public class PendingQueryTests
{
    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(7, 7)]
    [InlineData(int.MaxValue, PendingQuery.MaxPage)]
    public void Normalized_ClampsThePage(int page, int expected)
    {
        Assert.Equal(expected, new PendingQuery(Page: page).Normalized().Page);
    }

    [Fact]
    public void Normalized_AbsurdPage_CannotOverflowTheSqlOffset()
    {
        var q = new PendingQuery(Page: int.MaxValue, PageSize: int.MaxValue).Normalized();

        var offset = checked((q.Page - 1) * q.PageSize);   // would throw OverflowException if the clamps were missing

        Assert.True(offset >= 0);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(100_000, PendingQuery.MaxPageSize)]
    public void Normalized_ClampsThePageSize(int size, int expected)
    {
        Assert.Equal(expected, new PendingQuery(PageSize: size).Normalized().PageSize);
    }

    [Theory]
    [InlineData("  ", null)]
    [InlineData("  shoes ", "shoes")]
    [InlineData(null, null)]
    public void Normalized_TrimsAndDropsBlankFilters(string? text, string? expected)
    {
        var q = new PendingQuery(Search: text, Category: text).Normalized();

        Assert.Equal(expected, q.Search);
        Assert.Equal(expected, q.Category);
    }

    [Fact]
    public void PagedResult_TotalPages_RoundsUp()
    {
        Assert.Equal(3, new PagedResult<int>(Array.Empty<int>(), 101, 1, 50).TotalPages);
        Assert.Equal(0, new PagedResult<int>(Array.Empty<int>(), 0, 1, 50).TotalPages);
    }
}
