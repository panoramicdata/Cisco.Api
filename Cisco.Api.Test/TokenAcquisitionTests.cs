using Cisco.Api.Exceptions;
using Cisco.Api.Security;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Cisco.Api.Test;

/// <summary>
/// Tests for a token endpoint that answers with something other than JSON, such as an HTML error page.
///
/// <para>
/// These are pure unit tests. They require no credentials, no configuration and no live API.
/// </para>
/// </summary>
public class TokenAcquisitionTests
{
	private const string HtmlPage = "<html><head><title>Service Unavailable</title></head><body>Please try again later.</body></html>";

	private const string TokenJson = "{\"access_token\":\"abc\",\"token_type\":\"Bearer\",\"expires_in\":3600}";

	/// <summary>
	/// An HTML answer counts as a failed attempt, so the next attempt can still get the token.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_HtmlThenJson_RetriesAndReturnsTheToken()
	{
		var handler = new QueuedResponseHandler(
			Response(HttpStatusCode.ServiceUnavailable, HtmlPage, "text/html"),
			Response(HttpStatusCode.OK, TokenJson, "application/json"));

		var token = await AcquireAsync(handler, maxAttemptCount: 3);

		token.AccessToken.Should().Be("abc");
		handler.RequestCount.Should().Be(2);
	}

	/// <summary>
	/// When every attempt gets HTML, the error carries what came back, so it can be reported.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_HtmlOnEveryAttempt_ThrowsWithTheStatusAndTheStartOfTheBody()
	{
		var handler = new QueuedResponseHandler(
			Response(HttpStatusCode.OK, HtmlPage, "text/html"),
			Response(HttpStatusCode.OK, HtmlPage, "text/html"),
			Response(HttpStatusCode.OK, HtmlPage, "text/html"));

		var act = () => AcquireAsync(handler, maxAttemptCount: 3);

		var thrown = await act.Should().ThrowAsync<CiscoApiException>();
		thrown.Which.Message.Should().Contain("HTTP 200").And.Contain("text/html").And.Contain("<title>Service Unavailable</title>");
		handler.RequestCount.Should().Be(3);
	}

	/// <summary>
	/// With the default single attempt there is no retry, only the clearer error.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_HtmlWithOneAttemptAllowed_ThrowsWithoutRetrying()
	{
		var handler = new QueuedResponseHandler(Response(HttpStatusCode.BadGateway, HtmlPage, "text/html"));

		var act = () => AcquireAsync(handler, maxAttemptCount: 1);

		var thrown = await act.Should().ThrowAsync<CiscoApiException>();
		thrown.Which.Message.Should().Contain("HTTP 502");
		handler.RequestCount.Should().Be(1);
	}

	/// <summary>
	/// A large page is cut down rather than copied into the message whole.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_LongNonJsonBody_QuotesOnlyItsStart()
	{
		var handler = new QueuedResponseHandler(Response(HttpStatusCode.OK, "<html>" + new string('x', 5000) + "</html>", "text/html"));

		var act = () => AcquireAsync(handler, maxAttemptCount: 1);

		var thrown = await act.Should().ThrowAsync<CiscoApiException>();
		thrown.Which.Message.Length.Should().BeLessThan(600);
	}

	/// <summary>
	/// An OAuth error answered in JSON keeps its existing handling.
	/// </summary>
	[Fact]
	public async Task AcquireAsync_JsonErrorResponse_StillGoesToTheErrorHandler()
	{
		var handler = new QueuedResponseHandler(
			Response(HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\",\"error_description\":\"bad\"}", "application/json"));
		var handledErrors = new List<string?>();

		var token = await TokenAcquisition.AcquireAsync(
			NullLogger.Instance,
			Options(maxAttemptCount: 3),
			() => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://token.example.invalid/") },
			() => new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded"),
			(response, _, _) =>
			{
				handledErrors.Add(response.Error);
				return Task.FromResult(false);
			},
			CancellationToken.None);

		token.Error.Should().Be("invalid_request");
		handledErrors.Should().ContainSingle().Which.Should().Be("invalid_request");
		handler.RequestCount.Should().Be(1);
	}

	private static Task<AccessTokenResponse> AcquireAsync(QueuedResponseHandler handler, int maxAttemptCount)
		=> TokenAcquisition.AcquireAsync(
			NullLogger.Instance,
			Options(maxAttemptCount),
			() => new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("https://token.example.invalid/") },
			() => new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded"),
			(_, _, _) => Task.FromResult(false),
			CancellationToken.None);

	private static CiscoClientOptions Options(int maxAttemptCount) => new()
	{
		ClientId = "id",
		ClientSecret = "secret",
		MaxAttemptCount = maxAttemptCount,
		RetryDelay = TimeSpan.Zero,
	};

	private static HttpResponseMessage Response(HttpStatusCode statusCode, string body, string mediaType)
		=> new(statusCode) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

	private sealed class QueuedResponseHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
	{
		private readonly Queue<HttpResponseMessage> _responses = new(responses);

		public int RequestCount { get; private set; }

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			RequestCount++;
			return Task.FromResult(_responses.Dequeue());
		}
	}
}
