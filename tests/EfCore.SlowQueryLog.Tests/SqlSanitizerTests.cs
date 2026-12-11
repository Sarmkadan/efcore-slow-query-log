using System;
using EfCore.SlowQueryLog.Reporting;
using Xunit;

namespace EfCore.SlowQueryLog.Tests;

/// <summary>
/// Tests for the <see cref="SqlSanitizer"/> class.
/// </summary>
public class SqlSanitizerTests
{
    [Theory]
    [InlineData('\\')]
    [InlineData('`')]
    [InlineData('*')]
    [InlineData('_')]
    [InlineData('{')]
    [InlineData('}')]
    [InlineData('[')]
    [InlineData(']')]
    [InlineData('(')]
    [InlineData(')')]
    [InlineData('#')]
    [InlineData('+')]
    [InlineData('-')]
    [InlineData('.')]
    [InlineData('!')]
    [InlineData('|')]
    public void EscapeMarkdown_EscapesEachSpecialCharacter(char specialCharacter)
    {
        Assert.Equal($"\\{specialCharacter}", SqlSanitizer.EscapeMarkdown(specialCharacter.ToString()));
    }

    [Fact]
    public void EscapeMarkdown_PassesPlainTextThrough()
    {
        Assert.Equal("SELECT 1", SqlSanitizer.EscapeMarkdown("SELECT 1"));
    }

    [Fact]
    public void EscapeMarkdown_ThrowsForNull()
    {
        Assert.Throws<ArgumentNullException>(() => SqlSanitizer.EscapeMarkdown(null!));
    }

    [Fact]
    public void EscapeMarkdown_ReturnsEmptyForEmptyInput()
    {
        Assert.Empty(SqlSanitizer.EscapeMarkdown(string.Empty));
    }

    [Fact]
    public void SanitizeSql_WithZeroMaxLength_DoesNotTruncate()
    {
        Assert.Equal("SELECT \\* FROM Users", SqlSanitizer.SanitizeSql("SELECT * FROM Users", 0));
    }

    [Fact]
    public void SanitizeSql_WithMaxLength_TruncatesAndAppendsEllipsis()
    {
        Assert.Equal("abcde...", SqlSanitizer.SanitizeSql("abcdefghij", 8));
    }

    [Theory]
    [InlineData(1, "a")]
    [InlineData(2, "ab")]
    [InlineData(3, "abc")]
    public void SanitizeSql_WithMaxLengthAtMostEllipsisLength_TruncatesWithoutEllipsis(int maxLength, string expected)
    {
        Assert.Equal(expected, SqlSanitizer.SanitizeSql("abcdefghij", maxLength));
    }

    [Fact]
    public void SanitizeSql_WithMaxLengthEqualToLength_DoesNotTruncate()
    {
        Assert.Equal("abcdefgh", SqlSanitizer.SanitizeSql("abcdefgh", 8));
    }

    [Fact]
    public void SanitizeSql_TruncatesRawTextBeforeEscaping_SoEscapedOutputCanExceedMaxLength()
    {
        // maxLength counts raw characters: "a.b" (3 raw) + "..." = 6; the escaping backslash is added afterwards.
        Assert.Equal("a\\.b...", SqlSanitizer.SanitizeSql("a.b.c.d.e", 6));
    }

    [Fact]
    public void EscapeMarkdown_EscapesPipeSoSqlCannotSplitTableCell()
    {
        Assert.Equal("SELECT a \\| b", SqlSanitizer.EscapeMarkdown("SELECT a | b"));
    }

    [Fact(Skip = "Bug: EscapeMarkdown does not escape or replace '\\n' or '\\r'. A multi-line SQL text therefore " +
                 "breaks the GFM table row that SlowQueryMarkdownReportGenerator writes it into. Output should contain no raw line breaks.")]
    public void EscapeMarkdown_LeavesNoRawLineBreaksForTableCell()
    {
        var result = SqlSanitizer.EscapeMarkdown("SELECT 1\nFROM t\r\nWHERE a = 1");

        Assert.DoesNotContain('\n', result);
        Assert.DoesNotContain('\r', result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NULL")]
    [InlineData("(none)")]
    public void RedactParameterValue_PassesSpecialValuesThrough(string? value)
    {
        Assert.Equal(value, SqlSanitizer.RedactParameterValue(value!));
    }

    [Fact]
    public void RedactParameterValue_RedactsSensitiveParameterName()
    {
        Assert.Equal("?", SqlSanitizer.RedactParameterValue("hunter2", "@password"));
    }

    [Fact]
    public void RedactParameterValue_RedactsSensitiveValue()
    {
        Assert.Equal("?", SqlSanitizer.RedactParameterValue("contains-a-secret"));
    }

    [Fact]
    public void RedactParameterValue_RedactsValueContainingBearerCredential()
    {
        Assert.Equal("?", SqlSanitizer.RedactParameterValue("Bearer abc"));
    }

    [Theory]
    [InlineData("@userId")]
    [InlineData("@keyword")]
    public void RedactParameterValue_NameMatchIsSubstring_OverRedactsUserIdAndKeyword(string parameterName)
    {
        // Name matching is a case-insensitive substring check, so "user" in "@userId" and "key" in "@keyword" redact
        // harmless values too. This is deliberate over-redaction, documented here so a change to it is visible.
        Assert.Equal("?", SqlSanitizer.RedactParameterValue("42", parameterName));
    }

    [Fact]
    public void RedactParameterValue_TruncatesLongValues()
    {
        var value = new string('x', 1001);

        var result = SqlSanitizer.RedactParameterValue(value);

        Assert.Equal(new string('x', 500) + "... [truncated]", result);
    }

    [Fact]
    public void RedactParameterValue_DoesNotTruncateValueOfExactlyMaxLength()
    {
        var value = new string('x', 1000);

        Assert.Equal(value, SqlSanitizer.RedactParameterValue(value));
    }

    [Fact]
    public void SanitizeParameters_RedactsOnlySensitiveEntries()
    {
        Assert.Equal("@id=5, @password=?", SqlSanitizer.SanitizeParameters("@id=5, @password=hunter2"));
    }

    [Fact]
    public void SanitizeParameters_PassesNonKeyValuePartsThrough()
    {
        Assert.Equal("command text, @id=5", SqlSanitizer.SanitizeParameters("command text, @id=5"));
    }

    [Fact]
    public void SanitizeParameters_RedactsSensitiveValueContainingSeparator()
    {
        var result = SqlSanitizer.SanitizeParameters("@password=abc, x=1");

        Assert.Equal("@password=?", result);
        Assert.DoesNotContain("abc", result);
        Assert.DoesNotContain("x=1", result);
    }

    [Fact]
    public void SanitizeParameters_DropsFragmentsAfterSensitiveValueContainingSeparator()
    {
        Assert.Equal("@id=5, @password=?", SqlSanitizer.SanitizeParameters("@id=5, @password=abc, x=1, @other=9"));
    }

    [Fact]
    public void SanitizeParameters_RedactsContinuationFragmentWithSensitiveKeyword()
    {
        Assert.Equal("@note=ok, ?", SqlSanitizer.SanitizeParameters("@note=ok, my password, x=1"));
    }

    [Fact]
    public void SanitizeParameter_FormatsNameAndValue()
    {
        Assert.Equal("@count=42", SqlSanitizer.SanitizeParameter("@count", 42));
    }

    [Fact]
    public void SanitizeParameter_ThrowsForNullName()
    {
        Assert.Throws<ArgumentNullException>(() => SqlSanitizer.SanitizeParameter(null!, 42));
    }

    [Fact]
    public void SanitizeParameter_RendersNullValueAsNullLiteral()
    {
        Assert.Equal("@value=NULL", SqlSanitizer.SanitizeParameter("@value", null));
    }

    [Fact]
    public void SanitizeParameter_WithSensitiveNameAndNullValue_KeepsNullLiteral()
    {
        // "NULL" is a pass-through value, so a null secret is not replaced with the redaction placeholder.
        Assert.Equal("@password=NULL", SqlSanitizer.SanitizeParameter("@password", null));
    }
}
