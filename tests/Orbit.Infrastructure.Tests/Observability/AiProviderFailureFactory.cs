using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;

namespace Orbit.Infrastructure.Tests.Observability;

/// <summary>
/// Builds the exception the OpenAI client throws: the real <see cref="ClientPipeline"/> sends the request to a
/// stub handler, and <see cref="ClientResultException"/> wraps the response it got back.
/// </summary>
internal static class AiProviderFailureFactory
{
    public const string Message = "Service request failed.";

    public static ClientResultException WithStatus(HttpStatusCode status, string body = "")
    {
        var pipeline = ClientPipeline.Create(new ClientPipelineOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(new FixedStatusHandler(status, body))),
            RetryPolicy = new ClientRetryPolicy(0),
        });
        using var message = pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = new Uri("https://api.openai.com/v1/responses");
        pipeline.Send(message);
        return new ClientResultException(message.Response!);
    }

    public static ClientResultException WithoutResponse() =>
        new(Message, response: null, new HttpRequestException("Connection reset by peer"));

    private sealed class FixedStatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Build(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Build(request));

        private HttpResponseMessage Build(HttpRequestMessage request) =>
            new(status) { RequestMessage = request, Content = new StringContent(body) };
    }
}
