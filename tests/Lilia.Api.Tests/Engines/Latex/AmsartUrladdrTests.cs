using FluentAssertions;
using Lilia.Engines.Publishers;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// amsart's <c>\urladdr</c> (an author's web address) was lost on import (4 Dec 2026, the amsart note's fixture): the title
/// block kept the author's \address, \curraddr and \email, not the URL. It is now a line of the author's, marked "URL: ",
/// which amsart's front matter writes back as <c>\urladdr</c>, with its tilde as typed (amsart prints ~ as a tilde there).
/// </summary>
public class AmsartUrladdrTests
{
    private const string Source = @"\documentclass{amsart}
\begin{document}
\title{Sample}
\author{Ben Sample}
\address{Institute of Samples, Sampleville}
\email{ben@example.org}
\urladdr{https://example.org/~ben}
\author{Ada Example}
\address{Example University}
\urladdr[Personal page]{http://www.example.edu/ada_e/}
\maketitle
Body.
\end{document}";

    [Fact]
    public async Task The_URL_is_kept_with_its_author()
    {
        var doc = await new LatexParser().ParseTextAsync(Source);

        doc.Metadata.Author.Should().Contain("URL: https://example.org/~ben").And.Contain("URL: http://www.example.edu/ada_e/");
        doc.Elements.OfType<ImportParagraph>().Should().NotContain(p => p.Text.Contains("example.org/") || p.Text.Contains("example.edu/"));
    }

    [Fact]
    public async Task Amsart_writes_it_back_as_urladdr_after_the_email()
    {
        var doc = await new LatexParser().ParseTextAsync(Source);

        var (pre, _) = PublisherClasses.FrontMatter("amsart", "Sample", doc.Metadata.Author, null, [], Lilia.Api.Services.LaTeXExportService.FormatTitleMetaLatex, "Sample");

        pre.Should().Contain("\\author{Ben Sample}\n\\address{Institute of Samples, Sampleville}\n\\email{ben@example.org}\n\\urladdr{https://example.org/~ben}")
            .And.Contain(@"\urladdr{http://www.example.edu/ada\_e/}").And.NotContain("URL:");
    }
}
