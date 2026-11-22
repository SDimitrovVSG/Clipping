using System.Text.Json;

namespace Clipping.Tests;

[TestFixture]
[Category("Unit")]
public class ClipSelectionTests
{
    [Test]
    public void ParsedRangeUsesExactSourceTimesAndSpeech()
    {
        var clip = Parse(TestData.Response(TestData.Proposal)).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(clip.StartSeconds, Is.EqualTo(0));
            Assert.That(clip.EndSeconds, Is.EqualTo(20));
            Assert.That(clip.DurationSeconds, Is.EqualTo(20));
            Assert.That(clip.StartSegment, Is.EqualTo(0));
            Assert.That(clip.EndSegment, Is.EqualTo(1));
            Assert.That(clip.OpeningHook, Is.EqualTo("This is sentence 0."));
            Assert.That(clip.EngagementScore, Is.EqualTo(8));
        }
    }

    [TestCase("rangeId")]
    [TestCase("title")]
    [TestCase("description")]
    [TestCase("openingHook")]
    [TestCase("reason")]
    [TestCase("sourceQuote")]
    [TestCase("engagementScore")]
    public void EverySchemaPropertyIsRequired(string property)
    {
        var proposal = TestData.Proposal;
        proposal.Remove(property);
        Assert.That(() => Parse(TestData.Response(proposal)), Throws.TypeOf<ClipResponseException>());
    }

    [TestCase("rangeId", -1)]
    [TestCase("rangeId", 10000)]
    [TestCase("rangeId", 0.5)]
    [TestCase("engagementScore", 0)]
    [TestCase("engagementScore", 11)]
    [TestCase("engagementScore", 8.5)]
    [TestCase("engagementScore", "8")]
    [TestCase("title", "")]
    [TestCase("title", null)]
    [TestCase("reason", "   ")]
    [TestCase("sourceQuote", "Fabricated words.")]
    [TestCase("openingHook", "This is sentence 8.")]
    [TestCase("extra", "unexpected")]
    [TestCase("startSeconds", 0)]
    public void InvalidSchemaOrUngroundedSpeechIsRejected(string property, object? value)
    {
        var proposal = TestData.Proposal;
        proposal[property] = value;
        Assert.That(() => Parse(TestData.Response(proposal)), Throws.TypeOf<ClipResponseException>());
    }

    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{}")]
    [TestCase("{\"clips\":[],\"clips\":[]}")]
    public void MalformedDuplicateOrWrongShapedJsonIsRejected(string json) =>
        Assert.That(() => Parse(json), Throws.TypeOf<ClipResponseException>());

    [Test]
    public void ExactDurationBoundaryIsAcceptedAndFractionalLimitsAreHonored()
    {
        var exact = ClipCandidateParser.Parse(TestData.Response(TestData.Proposal), TestData.Transcript, new(1, 20, 20, 20), 0, 11);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exact.Single().DurationSeconds, Is.EqualTo(20));
            Assert.That(ClipRanges.Create(TestData.Transcript, new(1, 20.001, 40, 25), 0, 11), Has.All.Matches<ClipRange>(r => r.DurationSeconds >= 20.001));
            Assert.That(ClipRanges.Create(TestData.Transcript, new(1, 5, 19.999, 10), 0, 11), Has.All.Matches<ClipRange>(r => r.DurationSeconds <= 19.999));
        }
    }

    [Test]
    public void EmptyWindowOutputDoesNotFabricateCandidates() => Assert.That(Parse("{\"clips\":[]}"), Is.Empty);

    [Test]
    public void ModelSelectionGetsExactOpeningSpeechWithoutAskingTheModelForQuotes()
    {
        var proposal = TestData.Proposal;
        proposal.Remove("openingHook");
        proposal.Remove("sourceQuote");
        var selection = ClipCandidateParser.ParseSelection(TestData.Response(proposal), TestData.Transcript, TestData.Settings, 0, 11).Single();
        Assert.That(selection.OpeningHook, Is.EqualTo("This is sentence 0."));
        Assert.That(selection.SourceQuote, Is.EqualTo(selection.OpeningHook));
        Assert.That(selection.StartSeconds, Is.Zero);
        Assert.That(selection.EndSeconds, Is.EqualTo(20));
        Assert.That(() => ClipCandidateParser.ValidateSaved(new("safe", TestData.Settings, [selection], []), TestData.Transcript), Throws.Nothing);
    }

    [Test]
    public void ModelCannotSupplyFabricatedQuoteFields()
    {
        var proposal = TestData.Proposal;
        proposal["openingHook"] = "Invented opening";
        Assert.That(() => ClipCandidateParser.ParseSelection(TestData.Response(proposal), TestData.Transcript, TestData.Settings, 0, 11),
            Throws.TypeOf<ClipResponseException>().With.Message.Contains("unexpected property"));
    }

    [Test]
    public void DerivedQuotesRespectUnicodeLengthWithoutSplittingSurrogates()
    {
        var speech = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600), 350)) + ".";
        var transcript = new Transcript(20, "en", "tiny", "word estimates", [new(0, 20, speech)], []);
        var json = """{"clips":[{"rangeId":0,"title":"Title","description":"Description","reason":"Reason","engagementScore":8}]}""";
        var clip = ClipCandidateParser.ParseSelection(json, transcript, new(1, 15, 60, 30), 0, 0).Single();
        Assert.That(clip.OpeningHook, Is.EqualTo(string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600), 300))));
        Assert.That(clip.SourceQuote, Is.EqualTo(clip.OpeningHook));
    }

    [TestCase(-1)]
    [TestCase(10000)]
    public void QuoteDerivationDoesNotRelaxRangeValidation(int rangeId)
    {
        var proposal = TestData.Proposal;
        proposal.Remove("openingHook");
        proposal.Remove("sourceQuote");
        proposal["rangeId"] = rangeId;
        Assert.That(() => ClipCandidateParser.ParseSelection(TestData.Response(proposal), TestData.Transcript, TestData.Settings, 0, 11), Throws.TypeOf<ClipResponseException>());
    }

    [TestCase(0, 15, 40, 25)]
    [TestCase(11, 15, 40, 25)]
    [TestCase(1, 4, 40, 25)]
    [TestCase(1, 15, 181, 25)]
    [TestCase(1, 30, 20, 25)]
    [TestCase(1, 15, 40, 50)]
    [TestCase(1, double.NaN, 40, 25)]
    public void InvalidSelectionLimitsAreRejected(int count, double minimum, double maximum, double preferred) =>
        Assert.That(new ClipSelectionSettings(count, minimum, maximum, preferred).IsValid, Is.False);

    [Test]
    public void SavedCandidatesRejectTimestampDriftAndOverlap()
    {
        var selection = TestData.Selection;
        Assert.That(() => ClipCandidateParser.ValidateSaved(selection, TestData.Transcript), Throws.Nothing);
        Assert.That(() => ClipCandidateParser.ValidateSaved(selection with { Candidates = [selection.Candidates[0] with { StartSeconds = 0.001 }] }, TestData.Transcript), Throws.TypeOf<ProcessingException>());
        Assert.That(() => ClipCandidateParser.ValidateSaved(selection with { Candidates = [selection.Candidates[0], selection.Candidates[0] with { Id = Guid.NewGuid() }] }, TestData.Transcript), Throws.TypeOf<ProcessingException>());
    }

    private static IReadOnlyList<ClipCandidate> Parse(string json) => ClipCandidateParser.Parse(json, TestData.Transcript, TestData.Settings, 0, 11);
}