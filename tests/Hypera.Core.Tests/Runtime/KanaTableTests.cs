using System.Text;
using Hypera.Runtime;
using Xunit;

namespace Hypera.Tests.Runtime;

/// <summary>The written-out kana tables say what FormKC says on a host that has it.</summary>
public sealed class KanaTableTests
{
    [Fact]
    public void WidthConversionsAgreeWithFormKC()
    {
        for (char c = '\uFF61'; c <= '\uFF9F'; c++)
        {
            foreach (string mark in new[] { "", "\uFF9E", "\uFF9F" })
            {
                string half = c + mark;
                string wide = half.Normalize(NormalizationForm.FormKC);
                Assert.Equal(wide, EastAsianStringOps.ToFull(half));
                Assert.Equal(half, EastAsianStringOps.ToHalf(wide));
            }
        }
    }
}
