using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class CommitSubjectFormatterTests
{
    [Theory]
    [InlineData(null, "(без описания)")]
    [InlineData("", "(без описания)")]
    [InlineData("   ", "(без описания)")]
    [InlineData("feat: short subject", "feat: short subject")]
    [InlineData("  padded subject  ", "padded subject")]
    public void Format_ShortOrEmptySubjects(string? subject, string expected)
    {
        Assert.Equal(expected, CommitSubjectFormatter.Format(subject));
    }

    [Fact]
    public void Format_LongSubject_ClampsToMaxLengthWithEllipsis()
    {
        string subject = new string('a', 80);
        string result = CommitSubjectFormatter.Format(subject);

        Assert.Equal(CommitSubjectFormatter.MaxLength, result.Length);
        Assert.EndsWith("…", result);
        Assert.Equal(new string('a', CommitSubjectFormatter.MaxLength - 1) + "…", result);
    }

    [Fact]
    public void Format_ExactlyAtMaxLength_IsNotClamped()
    {
        string subject = new string('b', CommitSubjectFormatter.MaxLength);
        Assert.Equal(subject, CommitSubjectFormatter.Format(subject));
    }

    [Fact]
    public void Format_OneOverMaxLength_IsClamped()
    {
        string subject = new string('c', CommitSubjectFormatter.MaxLength + 1);
        string result = CommitSubjectFormatter.Format(subject);

        Assert.Equal(CommitSubjectFormatter.MaxLength, result.Length);
        Assert.EndsWith("…", result);
    }

    [Fact]
    public void Format_SurrogatePairAtBoundary_IsNotSplit()
    {
        // 54 ascii + one astral emoji (2 UTF-16 units) lands the cut at 55
        // right between the surrogate halves; the formatter must back off
        // to before the pair instead of emitting a lone high surrogate.
        string subject = new string('d', 54) + "\U0001F600" + new string('e', 10);
        string result = CommitSubjectFormatter.Format(subject);

        // Naive [..55] slicing would keep the lone high surrogate at 54;
        // the formatter must back off to before the whole pair.
        Assert.Equal(new string('d', 54) + "…", result);
    }

    [Fact]
    public void Format_TwoAstralCharsStraddlingCut_SecondExcludedWholly()
    {
        // emoji1 at 53-54 (kept whole), emoji2 at 55-56 (excluded whole):
        // the cut index 55 is emoji2's HIGH surrogate, so no backoff runs
        // and the prefix still ends on a clean pair boundary.
        string subject = new string('d', 53) + "\U0001F600\U0001F601" + new string('e', 10);
        string result = CommitSubjectFormatter.Format(subject);

        Assert.Equal(new string('d', 53) + "\U0001F600…", result);
        Assert.Equal(CommitSubjectFormatter.MaxLength, result.Length);
    }
}
