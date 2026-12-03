using Cisco.Api.Security;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Cisco.Api.Test;

/// <summary>
/// Tests for a request that is cancelled, by HttpClient.Timeout or by the caller, while the handler is sending it.
///
/// <para>
/// The handlers used to catch the cancellation, retry on the same already-cancelled token (each retry failing at
/// once) and wrap the last failure in a CiscoApiException reading "A task was canceled.", so a timeout never
/// surfaced as one and was never really retried. A cancelled request now passes through untouched, and HttpClient
/// reports its own timeout.
/// </para>
///
/// <para>
/// These run against a local HttpListener. They require no credentials, no configuration and no live API.
/// </para>
/// </summary>
public class HandlerCancellationTests
{
	/// <summary>
	/// A request that outlives HttpClient.Timeout surfaces as HttpClient's own timeout, and is sent once.
	/// </summary>
	[Fact]
	public async Task StandardHandler_Timeout_SurfacesAsAnHttpClientTimeoutWithoutRetrying()
	{
		using var server = new LocalServer();
		using var client = StandardClient(server, TimeSpan.FromSeconds(1));

		var act = () => client.GetAsync("hang", TestContext.Current.CancellationToken);

		var thrown = await act.Should().ThrowAsync<TaskCanceledException>();
		thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
		server.HangCount.Should().Be(1);
	}

	/// <summary>
	/// The caller's own cancellation passes through as a cancellation, not wrapped and not reported as a timeout.
	/// </summary>
	[Fact]
	public async Task StandardHandler_CallerCancellation_PassesThroughUntouched()
	{
		using var server = new LocalServer();
		using var client = StandardClient(server, System.Threading.Timeout.InfiniteTimeSpan);
		using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

		var act = () => client.GetAsync("hang", cancellation.Token);

		var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
		(thrown.Which.InnerException is TimeoutException).Should().BeFalse();
		server.HangCount.Should().Be(1);
	}

	/// <summary>
	/// A dropped connection is still retried, so only cancellations changed.
	/// </summary>
	[Fact]
	public async Task StandardHandler_DroppedConnection_IsStillRetried()
	{
		using var server = new LocalServer();
		using var dropping = new DroppingServer();
		using var client = StandardClient(server, TimeSpan.FromSeconds(10));

		using var response = await client.GetAsync(dropping.Uri, TestContext.Current.CancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		dropping.RequestCount.Should().Be(2);
	}

	/// <summary>
	/// The Umbrella handler treats a timeout the same way.
	/// </summary>
	[Fact]
	public async Task UmbrellaHandler_Timeout_SurfacesAsAnHttpClientTimeoutWithoutRetrying()
	{
		using var server = new LocalServer();
		using var client = UmbrellaClient(server, TimeSpan.FromSeconds(1));

		var act = () => client.GetAsync("hang", TestContext.Current.CancellationToken);

		var thrown = await act.Should().ThrowAsync<TaskCanceledException>();
		thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
		server.HangCount.Should().Be(1);
	}

	/// <summary>
	/// The Umbrella handler still retries a dropped connection.
	/// </summary>
	[Fact]
	public async Task UmbrellaHandler_DroppedConnection_IsStillRetried()
	{
		using var server = new LocalServer();
		using var dropping = new DroppingServer();
		using var client = UmbrellaClient(server, TimeSpan.FromSeconds(10));

		using var response = await client.GetAsync(dropping.Uri, TestContext.Current.CancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		dropping.RequestCount.Should().Be(2);
	}

	private static HttpClient StandardClient(LocalServer server, TimeSpan timeout)
		=> new(new AuthenticatedHttpClientHandler(new Uri(server.BaseUri, "token"), Options(), NullLogger.Instance))
		{
			BaseAddress = server.BaseUri,
			Timeout = timeout,
		};

	private static HttpClient UmbrellaClient(LocalServer server, TimeSpan timeout)
	{
		var options = Options();
		options.ClientCredentialsNotSupported = [new CiscoClientCredentials { ClientId = "id", ClientSecret = "secret" }];
		return new(new AuthenticatedFastUmbrellaHttpClientHandler(new Uri(server.BaseUri, "token"), options, NullLogger.Instance))
		{
			BaseAddress = server.BaseUri,
			Timeout = timeout,
		};
	}

	private static CiscoClientOptions Options() => new()
	{
		ClientId = "id",
		ClientSecret = "secret",
		MaxAttemptCount = 3,
		RetryDelay = TimeSpan.FromMilliseconds(200),
	};

	/// <summary>A token endpoint and an endpoint that never answers.</summary>
	private sealed class LocalServer : IDisposable
	{
		private readonly HttpListener _listener = new();
		private readonly CancellationTokenSource _stop = new();
		private int _hangCount;

		public LocalServer()
		{
			BaseUri = new Uri($"http://localhost:{FreePort()}/");
			_listener.Prefixes.Add(BaseUri.ToString());
			_listener.Start();
			_ = Task.Run(AcceptLoopAsync);
		}

		public Uri BaseUri { get; }

		public int HangCount => Volatile.Read(ref _hangCount);

		public void Dispose()
		{
			_stop.Cancel();
			_listener.Close();
			_stop.Dispose();
		}

		private static int FreePort()
		{
			var probe = new TcpListener(IPAddress.Loopback, 0);
			probe.Start();
			var port = ((IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();
			return port;
		}

		private async Task AcceptLoopAsync()
		{
			while (_listener.IsListening)
			{
				HttpListenerContext context;
				try
				{
					context = await _listener.GetContextAsync().ConfigureAwait(false);
				}
				catch (Exception) when (!_listener.IsListening)
				{
					return;
				}

				_ = Task.Run(() => HandleAsync(context));
			}
		}

		private async Task HandleAsync(HttpListenerContext context)
		{
			switch (context.Request.Url!.AbsolutePath)
			{
				case "/token":
					await WriteAsync(context, "{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600}").ConfigureAwait(false);
					break;
				case "/hang":
					Interlocked.Increment(ref _hangCount);
					await Task.WhenAny(Task.Delay(System.Threading.Timeout.Infinite, _stop.Token)).ConfigureAwait(false);
					context.Response.Abort();
					break;
				default:
					context.Response.StatusCode = (int)HttpStatusCode.NotFound;
					context.Response.Close();
					break;
			}
		}

		private static async Task WriteAsync(HttpListenerContext context, string body)
		{
			var bytes = Encoding.UTF8.GetBytes(body);
			context.Response.ContentType = "application/json";
			context.Response.ContentLength64 = bytes.Length;
			await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
			context.Response.Close();
		}
	}

	/// <summary>
	/// Closes its first connection without answering and answers later ones with 200. Raw TCP, because HttpListener's
	/// Response.Abort still sends a response on Linux.
	/// </summary>
	private sealed class DroppingServer : IDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private int _requestCount;

		public DroppingServer()
		{
			_listener.Start();
			Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/flaky");
			_ = Task.Run(AcceptLoopAsync);
		}

		public Uri Uri { get; }

		public int RequestCount => Volatile.Read(ref _requestCount);

		public void Dispose() => _listener.Stop();

		private async Task AcceptLoopAsync()
		{
			while (true)
			{
				TcpClient client;
				try
				{
					client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is ObjectDisposedException or SocketException or InvalidOperationException)
				{
					return;
				}

				_ = Task.Run(() => HandleAsync(client));
			}
		}

		private async Task HandleAsync(TcpClient client)
		{
			using (client)
			{
				var stream = client.GetStream();
				await ReadRequestHeadAsync(stream).ConfigureAwait(false);
				if (Interlocked.Increment(ref _requestCount) == 1)
				{
					return;
				}

				var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
				await stream.WriteAsync(bytes).ConfigureAwait(false);
			}
		}

		private static async Task ReadRequestHeadAsync(NetworkStream stream)
		{
			var buffer = new byte[4096];
			var head = new StringBuilder();
			while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
			{
				var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
				if (read == 0)
				{
					return;
				}

				head.Append(Encoding.ASCII.GetString(buffer, 0, read));
			}
		}
	}
}
