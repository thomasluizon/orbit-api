using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Configuration;

namespace Orbit.Infrastructure.Tests.AI;

public class AudioTranscriptionServiceTests
{
    [Theory]
    [InlineData("You", 0.92, -1.4)]
    [InlineData("Subs by www.zeoranger.co.uk", 0.88, -1.8)]
    [InlineData("Legendas pela comunidade Amara.org", 0.97, -2.1)]
    [InlineData("you", 0.8, -0.5)]
    [InlineData("you", 0.61, -0.1)]
    public async Task SilentSegment_ReturnsEmptyTranscriptionError(string invented, double noSpeech, double logProb)
    {
        var result = await Transcribe(Verbose((invented, noSpeech, logProb)));

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorMessages.AudioTranscriptionEmpty.Code);
    }

    [Theory]
    [InlineData("Add a habit to drink water every day", "en")]
    [InlineData("Adicionar o hábito de beber água todo dia", "pt-BR")]
    public async Task SpeechSegment_ReturnsItsText(string spoken, string language)
    {
        var result = await Transcribe(Verbose((" " + spoken, 0.03, -0.25)), language);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(spoken);
    }

    [Theory]
    [InlineData(0.1, -1.6)]
    [InlineData(0.6, -0.3)]
    public async Task SegmentWithNoSpeechAtOrBelowThreshold_IsKept(double noSpeech, double logProb)
    {
        var result = await Transcribe(Verbose(("Log my run", noSpeech, logProb)));

        result.Value.Should().Be("Log my run");
    }

    [Fact]
    public async Task EachSegment_LogsItsValuesAndNeverItsText()
    {
        var logger = new CapturingLogger();

        await Transcribe(new Capture(Verbose(("Log my run", 0.02, -0.2), ("secret words", 0.8, -0.5))), "en", logger);

        logger.Messages.Should().HaveCount(2);
        logger.Messages[0].Should().Contain("0.02").And.Contain("-0.2").And.Contain("1").And.Contain("dropped=False");
        logger.Messages[1].Should().Contain("0.8").And.Contain("-0.5").And.Contain("dropped=True");
        logger.Messages.Should().AllSatisfy(m => m.Should().NotContain("Log my run").And.NotContain("secret"));
    }

    [Fact]
    public async Task SegmentLog_IsDebugDetail_NotInformation()
    {
        var logger = new CapturingLogger();

        await Transcribe(new Capture(Verbose(("Log my run", 0.02, -0.2))), "en", logger);

        logger.Levels.Should().Equal(LogLevel.Debug);
    }

    [Fact]
    public async Task MixedSegments_DropsOnlyTheSilentOne()
    {
        var result = await Transcribe(Verbose(("Log my run", 0.02, -0.2), ("You", 0.95, -1.9), ("and my swim", 0.05, -0.4)));

        result.Value.Should().Be("Log my run and my swim");
    }

    [Fact]
    public async Task NoSegments_ReturnsEmptyTranscriptionError()
    {
        var result = await Transcribe("""{"task":"transcribe","language":"en","duration":2.0,"text":"You","segments":[]}""");

        result.ErrorCode.Should().Be(ErrorMessages.AudioTranscriptionEmpty.Code);
    }

    [Fact]
    public async Task Request_AsksForVerboseSegments()
    {
        var capture = new Capture(Verbose(("Log my run", 0.02, -0.2)));

        await Transcribe(capture);

        capture.Body.Should().Contain("verbose_json").And.Contain("segment");
    }

    private static Task<Result<string>> Transcribe(string json, string language = "en") =>
        Transcribe(new Capture(json), language);

    private static async Task<Result<string>> Transcribe(Capture capture, string language = "en", ILogger<AudioTranscriptionService>? logger = null)
    {
        var flags = Substitute.For<IFeatureFlagService>();
        var service = new AudioTranscriptionService(Options.Create(new AiSettings
        {
            ApiKey = "test-key",
            BaseUrl = "https://orbit.test/v1",
            MaxRetries = 0
        }), logger ?? NullLogger<AudioTranscriptionService>.Instance,
            new HttpClientPipelineTransport(new HttpClient(capture)), flags);
        using var audio = AudioTranscriptionBudgetTests.Wave();
        return await service.TranscribeAsync(audio, "recording.wav", language);
    }

    private static string Verbose(params (string Text, double NoSpeech, double LogProb)[] segments)
    {
        var rows = segments.Select((s, i) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $$"""{"id":{{i}},"seek":0,"start":{{i}}.0,"end":{{i + 1}}.0,"text":"{{s.Text}}","tokens":[1],"temperature":0.0,"avg_logprob":{{s.LogProb}},"compression_ratio":1.0,"no_speech_prob":{{s.NoSpeech}}}"""));
        var text = string.Concat(segments.Select(s => s.Text));
        return $$"""{"task":"transcribe","language":"en","duration":2.0,"text":"{{text}}","segments":[{{string.Join(',', rows)}}]}""";
    }

    private sealed class CapturingLogger : ILogger<AudioTranscriptionService>
    {
        internal List<string> Messages { get; } = [];

        internal List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class Capture(string json) : HttpMessageHandler
    {
        internal string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
