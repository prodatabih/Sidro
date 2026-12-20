using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Core.Parsing;

namespace Sidro.Tests;

public class CoreTests
{
    private static readonly CategoryLookup[] SampleCategories =
    [
        new(SidroIds.CategoryBills, "Računi"),
        new(SidroIds.CategoryWork, "Posao"),
        new(SidroIds.CategoryPersonal, "Lično")
    ];

    [Fact]
    public void QuickCaptureParser_ParsesTokensAndPreservesUnknownTags()
    {
        // Wednesday 2026-12-16 -> @petak is Friday 2026-12-18
        var today = new DateOnly(2026, 12, 16);
        var res = QuickCaptureParser.Parse(
            "Plati struju #racuni #nepoznato @petak 14:00 !1 !p",
            SampleCategories,
            today);

        Assert.Equal("Plati struju #nepoznato", res.Title);
        Assert.Equal([SidroIds.CategoryBills], res.CategoryIds);
        Assert.Equal("2026-12-18", res.DueOn);
        Assert.Equal("14:00", res.DueTime);
        Assert.Equal(1, res.Priority);
        Assert.True(res.IsPrivate);
        Assert.False(res.OpenVault);
    }

    [Fact]
    public void QuickCaptureParser_SefTokenNeverLeavesTitle()
    {
        var res = QuickCaptureParser.Parse("!sef moj-tajni-pin 1234", SampleCategories, new DateOnly(2026, 12, 16));
        Assert.True(res.OpenVault);
        Assert.Equal(string.Empty, res.Title);
    }

    [Fact]
    public void QuickCaptureParser_ParsesIsoDateAndRelativeDates()
    {
        var today = new DateOnly(2026, 12, 19);

        var r1 = QuickCaptureParser.Parse("Sastanak @sutra 09:30", SampleCategories, today);
        Assert.Equal("2026-12-20", r1.DueOn);
        Assert.Equal("09:30", r1.DueTime);

        var r2 = QuickCaptureParser.Parse("Porez @2027-01-15", SampleCategories, today);
        Assert.Equal("2027-01-15", r2.DueOn);
        Assert.Null(r2.DueTime);
    }

    [Fact]
    public void SidroIds_EmailUuidV5IsDeterministicAcrossFormatting()
    {
        var (id1, ref1) = SidroIds.ForEmail("<ABC-123@Example.COM>", "a@b.com", "Subj", "Mon", "Body");
        var (id2, ref2) = SidroIds.ForEmail("abc-123@example.com", "other@b.com", "Other", "Tue", "Other");

        Assert.Equal(id1, id2);
        Assert.Equal("msg:abc-123@example.com", ref1);
        Assert.Equal(ref1, ref2);
    }

    [Fact]
    public void TextFolding_FoldsDjAndBuildsSafeFtsQueries()
    {
        Assert.Equal("dordevic", TextFolding.Fold("Đorđević").Replace("ć", "c"));
        Assert.Contains("dord", TextFolding.Fold("Đorđević"));

        Assert.Equal("\"racun\"* \"telekom\"*", TextFolding.BuildFtsQuery("Račun telekom").Replace("č", "c"));
        Assert.Equal("\"tacna fraza\" \"racun\"*", TextFolding.BuildFtsQuery("\"tačna fraza\" račun")
            .Replace("č", "c"));

        // Injection / syntax characters should be neutralized cleanly
        var safe = TextFolding.BuildFtsQuery("foo\" OR NEAR(bar, 2) ^baz*");
        Assert.DoesNotContain("NEAR(", safe);
        Assert.DoesNotContain("^", safe);
    }

    [Fact]
    public void PrivacyEvaluator_EnforcesExactPrecedence()
    {
        var rules = new List<PrivacyRuleEntity>
        {
            new() { Id = "r1", MatchType = PrivacyMatchTypes.SenderDomain, Pattern = "banka.ba", AiAccess = AiAccessValues.Deny },
            new() { Id = "r2", MatchType = PrivacyMatchTypes.SubjectContains, Pattern = "račun", AiAccess = AiAccessValues.Allow }
        };

        // 1. Explicit private (!p / Shift) always wins
        var d1 = PrivacyEvaluator.Evaluate(true, SourceTypes.Email, "info@other.ba", "Račun", rules);
        Assert.Equal(AiAccessValues.Deny, d1.AiAccess);
        Assert.Equal("private_drop", d1.Why);

        // 2. First matching rule wins
        var d2 = PrivacyEvaluator.Evaluate(false, SourceTypes.Email, "izvod@mail.banka.ba", "Mjesečni račun", rules);
        Assert.Equal(AiAccessValues.Deny, d2.AiAccess);
        Assert.Equal("rule:r1", d2.Why);

        // 3. Default per source type
        var d3 = PrivacyEvaluator.Evaluate(false, SourceTypes.Email, "info@telekom.ba", "Obavijest", rules,
            new PrivacyDefaults(EmailDefault: AiAccessValues.Deny));
        Assert.Equal(AiAccessValues.Deny, d3.AiAccess);
        Assert.Equal("default", d3.Why);
    }

    [Fact]
    public void FileTypeSniffer_DetectsByContentNotExtension()
    {
        Assert.Equal(DetectedFileType.Pdf, FileTypeSniffer.Detect("%PDF-1.4\n..."u8));
        Assert.Equal(DetectedFileType.Msg, FileTypeSniffer.Detect(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00 }));
        Assert.Equal(DetectedFileType.Eml, FileTypeSniffer.Detect("From: test@example.com\r\nSubject: Hi\r\n\r\nBody"u8));
        Assert.Equal(DetectedFileType.Unsupported, FileTypeSniffer.Detect("MZ\x90\x00\x03\x00\x00\x00"u8));
    }

    [Fact]
    public void HtmlTextCleaner_RemovesScriptsStylesAndPreservesQuotes()
    {
        var html = """
            <html><head><style>body{color:red}</style></head>
            <body>
              <script>alert('xss')</script>
              <p>Molim uplatu do petka.</p>
              <img src="data:image/png;base64,AAAA" />
              <blockquote>Ranija poruka koja ostaje sačuvana.</blockquote>
            </body></html>
            """;

        var text = HtmlTextCleaner.ToPlainText(html);
        Assert.Contains("Molim uplatu do petka.", text);
        Assert.Contains("Ranija poruka koja ostaje sačuvana.", text);
        Assert.DoesNotContain("alert", text);
        Assert.DoesNotContain("color:red", text);
    }

    [Fact]
    public void EmailFileParser_ExtractsStandardInlineHeaderlessAndOctetStreamPdfsAndSkipsCidLogo()
    {
        var pdf1B64 = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n1\n%%EOF"));
        var pdf2B64 = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n2\n%%EOF"));
        var pdf3B64 = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n3\n%%EOF"));
        var pdf4B64 = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n4\n%%EOF"));
        var pngB64 = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var eml = $"""
            From: Fakture <fakture@firma.ba>
            To: korisnik@example.com
            Subject: Elektronska dostava računa za fakturu 1126
            Date: Thu, 17 Dec 2026 10:15:00 +0100
            Message-ID: <inv-1126@firma.ba>
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="B1"

            --B1
            Content-Type: text/plain; charset=utf-8

            U prilogu su faktura i specifikacija.
            --B1
            Content-Type: image/png; name="logo.png"
            Content-Disposition: inline; filename="logo.png"
            Content-ID: <logo@firma.ba>
            Content-Transfer-Encoding: base64

            {pngB64}
            --B1
            Content-Type: application/pdf; name="faktura_std.pdf"
            Content-Disposition: attachment; filename="faktura_std.pdf"
            Content-Transfer-Encoding: base64

            {pdf1B64}
            --B1
            Content-Type: application/pdf; name="faktura_inline.pdf"
            Content-Disposition: inline; filename="faktura_inline.pdf"
            Content-Transfer-Encoding: base64

            {pdf2B64}
            --B1
            Content-Type: application/pdf; name="specifikacija.pdf"
            Content-Transfer-Encoding: base64

            {pdf3B64}
            --B1
            Content-Type: application/octet-stream
            Content-Transfer-Encoding: base64

            {pdf4B64}
            --B1--
            """;

        var parsed = EmailFileParser.ParseEml(System.Text.Encoding.UTF8.GetBytes(eml));
        Assert.Equal(4, parsed.Attachments.Count);
        Assert.Contains(parsed.Attachments, a => a.FileName == "faktura_std.pdf" && a.MimeType == "application/pdf");
        Assert.Contains(parsed.Attachments, a => a.FileName == "faktura_inline.pdf" && a.MimeType == "application/pdf");
        Assert.Contains(parsed.Attachments, a => a.FileName == "specifikacija.pdf" && a.MimeType == "application/pdf");
        Assert.Contains(parsed.Attachments, a => a.FileName == "prilog_1.pdf" && a.MimeType == "application/pdf");
    }
}
