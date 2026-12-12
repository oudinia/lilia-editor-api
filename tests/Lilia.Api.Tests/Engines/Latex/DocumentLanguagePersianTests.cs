using System.Text.Json;
using FluentAssertions;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// Persian as a document language (12 Dec 2026, the accessible-maths audit): "fa" was saved as "auto", the text was read
/// as Arabic, so the PDF and EPUB were labelled Arabic (lang=ar) and the date took the Arabic month names. Now "fa" is a
/// language of its own, right to left like Arabic, in the same face (Amiri); Persian text reads as Persian.
/// </summary>
public class DocumentLanguagePersianTests
{
    private const string Persian = "این پژوهش کوتاه روش و نتایجی را که به دست آوردیم توصیف می‌کند. داده‌ها در سال گذشته گردآوری شدند.";
    private const string Arabic = "تصف هذه الدراسة القصيرة الطريقة والنتائج التي حصلنا عليها في المختبر خلال العام الماضي.";

    private static Document Doc(string language, string text) => new()
    {
        Id = Guid.NewGuid(), Title = "", Language = language,
        Blocks = new List<Block> { new() { Id = Guid.NewGuid(), Type = "paragraph", SortOrder = 0, Content = JsonDocument.Parse(JsonSerializer.Serialize(new { text })) } },
    };

    [Fact]
    public void Persian_is_a_language_set_like_Arabic()
    {
        var fa = DocumentLanguage.Specs["fa"];
        fa.Babel.Should().Be("persian");
        fa.Engine.Should().Be(LatexEngine.Lualatex);
        fa.Provide.Should().BeTrue();
        fa.Rtl.Should().BeTrue();
        fa.Cjk.Should().BeFalse();
        fa.Fonts.Should().Contain(@"\babelfont[persian]{rm}").And.Contain("Amiri-Regular.ttf").And.Contain("ItalicFont=Amiri-Bold.ttf");
        DocumentLanguage.Codes.Should().Contain("fa");
    }

    [Fact]
    public void The_pickers_list_comes_from_the_specs_with_each_language_s_names()
    {
        // Oussama (12 Dec 2026): "the language is backend only". The web's pickers read this list (GET /api/documents/languages).
        DocumentLanguage.Choices.Select(c => c.Code).Should().Equal(DocumentLanguage.Specs.Keys);
        DocumentLanguage.Choices.Should().OnlyContain(c => c.NativeName.Length > 0 && c.EnglishName.Length > 0 && c.Babel.Length > 0);
        DocumentLanguage.Choices.Select(c => c.Code).Should().NotContain(DocumentLanguage.Auto);
        DocumentLanguage.Choices.Single(c => c.Code == "fa").Should().Be(new DocumentLanguage.Choice("fa", "persian", true, "فارسی", "Persian"));
        DocumentLanguage.Choices.Where(c => c.Rtl).Select(c => c.Code).Should().BeEquivalentTo("ar", "fa", "he");
    }

    [Theory]
    [InlineData("fa", "fa")]
    [InlineData("FA", "fa")]
    [InlineData("fa-IR", "fa")]
    [InlineData("fa_AF", "fa")]
    public void The_code_is_kept_not_turned_into_auto(string raw, string stored) =>
        DocumentLanguage.Normalize(raw).Should().Be(stored);

    [Fact]
    public void Persian_is_written_in_the_Arabic_script()
    {
        DocumentLanguage.Script("fa").Should().Be("arabic");
        DocumentLanguage.Script("ar").Should().Be("arabic");
    }

    [Fact]
    public void The_preamble_loads_babel_persian_right_to_left_with_English_for_Latin_runs_code_and_references()
    {
        var preamble = DocumentLanguage.Preamble(DocumentLanguage.Specs["fa"]);
        preamble.Should().Contain(@"\usepackage[bidi=basic]{babel}").And.Contain(@"\babelprovide[import,main]{persian}")
            .And.Contain(@"\babelprovide[import,onchar=ids fonts]{english}").And.NotContain("{arabic}");
        preamble.Should().Contain(DocumentLanguage.RtlCodeHooks, "code reads left to right, as in Arabic").And.Contain(@"\def\liliaLtrRefs");
        preamble.Should().Contain(@"\setlocalecaption{persian}{figure}{شکل}", "babel spells it with the Arabic kaf");
        DocumentLanguage.Fonts(DocumentLanguage.Specs["fa"]).Should().Contain(DocumentLanguage.LeftToRightNumbers);
    }

    [Theory]
    [InlineData(Persian)]
    [InlineData("فرض کنید تابع پیوسته‌ای روی بازهٔ بسته داریم. آنگاه این تابع بیشینه و کمینهٔ خود را می‌گیرد.")]
    // Typed on an Arabic keyboard: Arabic yeh and kaf (ي ك), but Persian's own letters پ چ ژ گ.
    [InlineData("اين پژوهش كوتاه روش و نتايجي را كه به دست آورديم توصيف مي كند. گچ و ژاله و چاي و پنير و گل.")]
    public void Persian_text_reads_as_Persian(string text) =>
        DocumentLanguage.Detect(text).Should().Be("fa");

    [Theory]
    [InlineData(Arabic)]
    // An Arabic text naming a Persian city or two stays Arabic.
    [InlineData("زار الباحثون مدينة گرگان ثم أصفهان، وكتبوا تقريرا مفصلا عن المكتبات القديمة التي وجدوها هناك في الشتاء الماضي.")]
    public void Arabic_text_stays_Arabic(string text) =>
        DocumentLanguage.Detect(text).Should().Be("ar");

    [Fact]
    public void Urdu_is_not_called_Persian()
    {
        // Urdu shares پ چ ژ گ ی ک and has its own ٹ ڈ ڑ ں ے. Lilia has no Urdu: it keeps printing it as Arabic.
        DocumentLanguage.Detect("یہ ایک مختصر مطالعہ ہے جس میں ہم نے طریقہ کار اور نتائج بیان کیے ہیں۔ پچھلے سال ڈیٹا اکٹھا کیا گیا تھا اور بڑے نتائج ملے۔")
            .Should().Be("ar");
    }

    [Theory]
    [InlineData("fa", Persian, "fa")]
    [InlineData("auto", Persian, "fa")]
    [InlineData("en", Persian, "fa")]       // a setting that can't print the script gives way to the text's language
    [InlineData("fa", Arabic, "fa")]        // the setting chooses within its script: Arabic detection does not override it
    [InlineData("ar", Persian, "ar")]       // nor the other way round
    [InlineData("auto", Arabic, "ar")]
    public void The_setting_and_the_text_give_the_printed_language(string setting, string text, string printed) =>
        DocumentLanguage.For(Doc(setting, text)).Code.Should().Be(printed);

    [Fact]
    public void Theorems_and_captions_are_named_in_Persian_with_Persian_letters()
    {
        var spec = DocumentLanguage.Specs["fa"];
        var theorems = DocumentLanguage.TheoremNames(spec)!;
        theorems["theorem"].Should().Be("قضیه");
        theorems["lemma"].Should().Be("لم");
        theorems["definition"].Should().Be("تعریف");
        theorems["proposition"].Should().Be("گزاره");
        theorems.Keys.Should().BeEquivalentTo(DocumentLanguage.TheoremNamesByLanguage["ar"].Keys, "every environment Arabic names");

        var names = DocumentLanguage.Names(spec);
        names.Should().Be(new LanguageNames("چکیده", "شکل", "جدول", "مرجع\u200cها", "فهرست"));

        // Persian ی and ک (U+06CC, U+06A9), never Arabic ي, ك or ى.
        var all = string.Concat(theorems.Values) + names.Abstract + names.Figure + names.Table + names.References + names.Contents;
        all.Should().NotContainAny("\u064A", "\u0643", "\u0649");
    }

    [Fact]
    public void Word_marks_the_text_Persian_right_to_left() =>
        DocxExportService.WordLanguageTag("fa").Should().Be("fa-IR");

    [Fact]
    public void The_accessible_PDF_is_labelled_Persian()
    {
        var code = DocumentLanguage.For(Doc("auto", Persian)).Code;
        TaggedPdf.Apply("\\documentclass{article}\n\\begin{document}\nx\n\\end{document}\n", code, "آزمون").Latex
            .Should().StartWith(@"\DocumentMetadata{lang=fa,");
    }
}
