using ManualStudio.Desktop.ViewModels;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Batch upload must keep the page order the operator sees, not a raw string order.</summary>
public sealed class NaturalFileNameComparerTests
{
    private static IReadOnlyList<string> Sort(params string[] names) =>
        names.OrderBy(name => name, NaturalFileNameComparer.Instance).ToList();

    [Fact]
    public void Numbers_sort_by_value_not_by_text()
    {
        Assert.Equal(["1.png", "2.png", "10.png"], Sort("10.png", "2.png", "1.png"));
    }

    [Fact]
    public void Embedded_numbers_sort_naturally()
    {
        Assert.Equal(["page2-shot.png", "page10-shot.png"],
            Sort("page10-shot.png", "page2-shot.png"));
    }

    [Fact]
    public void Letter_case_does_not_affect_order()
    {
        Assert.Equal(["alpha.png", "beta.png"], Sort("beta.png", "alpha.png"));
    }

    [Fact]
    public void Leading_zeros_do_not_change_the_numeric_value()
    {
        Assert.Equal(["shot001.png", "shot002.png", "shot010.png"],
            Sort("shot010.png", "shot002.png", "shot001.png"));
    }

    [Fact]
    public void Different_lengths_compare_after_the_common_prefix()
    {
        Assert.Equal(["shot.png", "shot2.png"], Sort("shot2.png", "shot.png"));
    }
}
