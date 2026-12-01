using Taslim.Api.AcademicIntegration;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class AcademicPdfPagesTests
{
    [Fact]
    public void Extracted_physical_pages_preserve_blank_page_numbers_and_literal_document_labels()
    {
        const string extracted = "[Page 1]\n\n[Page 2]\nStudy notes\n [Page 3]\n [Document content truncated for context safety.]\n[Page 3]\nAppendix\n[Document content truncated for context safety.]\n";
        var pages = AcademicPdfPages.Read(extracted);
        Assert.Equal([2, 3], pages.Select(p => p.PageNumber).ToArray());
        Assert.Contains("[Page 3]", pages[0].Text);
        Assert.Contains("[Document content truncated for context safety.]", pages[0].Text);
        Assert.Equal("Appendix", pages[1].Text);
        Assert.Empty(AcademicPdfPages.Read("[Page 1]\n[Page 3]\nBroken boundary."));
        Assert.Empty(AcademicPdfPages.Read("[Page 1]\n[Page 2]\n"));
    }

    [Fact]
    public void Passage_must_be_short_and_match_the_exact_selected_page()
    {
        const string paper = "[Page 1]\nParticipants were interviewed.\n[Page 2]\nCompanies reviewed\npricing decisions.";
        Assert.Equal("Companies reviewed pricing decisions.", AcademicPdfPages.SelectPassage(paper, 2, "Companies reviewed  pricing decisions."));
        Assert.Null(AcademicPdfPages.SelectPassage(paper, 1, "Companies reviewed pricing decisions."));
        Assert.Null(AcademicPdfPages.SelectPassage(paper, 2, "companies reviewed pricing decisions."));
        Assert.Null(AcademicPdfPages.SelectPassage(paper, 3, "pricing"));
        var longPassage = string.Join(" ", Enumerable.Repeat("word", 26));
        Assert.Null(AcademicPdfPages.SelectPassage("[Page 1]\n" + longPassage, 1, longPassage));
        var spaced = longPassage.Replace(' ', '\u00a0');
        Assert.Null(AcademicPdfPages.SelectPassage("[Page 1]\n" + spaced, 1, spaced));
        var longWord = new string('a', 401);
        Assert.Null(AcademicPdfPages.SelectPassage("[Page 1]\n" + longWord, 1, longWord));
    }
}
