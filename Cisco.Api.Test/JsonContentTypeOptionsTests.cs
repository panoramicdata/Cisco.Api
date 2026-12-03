using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Xunit;

namespace Cisco.Api.Test;

/// <summary>
/// Tests for the options copy behind the Enterprise Agreement and Smart Accounts And Licensing clients, which used to
/// carry only the credentials and timeout, so the caller's retry, User-Agent and logging settings never reached them.
///
/// <para>
/// These are pure unit tests. They require no credentials, no configuration and no live API.
/// </para>
/// </summary>
public class JsonContentTypeOptionsTests
{
	// Not copied on purpose: read-only is inherited live through ReadOnlySource, and the copy sets its own content type.
	private static readonly HashSet<string> NotCopied = [nameof(CiscoClientOptions.IsReadOnly), nameof(CiscoClientOptions.UseJsonContentType)];

	/// <summary>
	/// Every public option the caller sets reaches the copy, so the retry, User-Agent and logging settings apply.
	/// </summary>
	[Fact]
	public void WithJsonContentType_CopiesEveryCallerOption()
	{
		var source = new CiscoClientOptions
		{
			Token = "token",
			ClientId = "id",
			ClientSecret = "secret",
			MaxAttemptCount = 7,
			RetryDelay = TimeSpan.FromSeconds(9),
			OnErrorEnsureRequestResponseHeadersLogged = true,
			HttpClientTimeoutSeconds = 42,
			ClientCredentialsNotSupported = [],
			UserAgent = "probe-agent/1.0",
			RetryInvalidClientTokenErrors = true,
			RetryInvalidClientTokenErrorsMaxAttemptCount = 11,
			RetryInvalidClientTokenErrorsRetryDelay = TimeSpan.FromSeconds(13),
		};

		var copy = CiscoClient.WithJsonContentType(source);

		foreach (var property in CopiedProperties())
		{
			property.GetValue(copy).Should().Be(property.GetValue(source), because: $"{property.Name} must reach the JSON clients");
		}
	}

	/// <summary>
	/// A new option fails this test until it is copied, or listed as deliberately not copied.
	/// </summary>
	[Fact]
	public void WithJsonContentType_CoversEveryPublicOption()
	{
		CopiedProperties().Select(p => p.Name).Should().BeEquivalentTo(
		[
			nameof(CiscoClientOptions.Token),
			nameof(CiscoClientOptions.ClientId),
			nameof(CiscoClientOptions.ClientSecret),
			nameof(CiscoClientOptions.MaxAttemptCount),
			nameof(CiscoClientOptions.RetryDelay),
			nameof(CiscoClientOptions.OnErrorEnsureRequestResponseHeadersLogged),
			nameof(CiscoClientOptions.HttpClientTimeoutSeconds),
			nameof(CiscoClientOptions.ClientCredentialsNotSupported),
			nameof(CiscoClientOptions.UserAgent),
			nameof(CiscoClientOptions.RetryInvalidClientTokenErrors),
			nameof(CiscoClientOptions.RetryInvalidClientTokenErrorsMaxAttemptCount),
			nameof(CiscoClientOptions.RetryInvalidClientTokenErrorsRetryDelay),
		]);
	}

	/// <summary>
	/// The copy sends JSON, and a read-only switch set on the caller's options later still applies to it.
	/// </summary>
	[Fact]
	public void WithJsonContentType_SetsJsonAndKeepsReadOnlyLive()
	{
		var source = new CiscoClientOptions { ClientId = "id", ClientSecret = "secret" };

		var copy = CiscoClient.WithJsonContentType(source);
		source.IsReadOnly = true;

		copy.UseJsonContentType.Should().BeTrue();
		copy.EffectiveIsReadOnly.Should().BeTrue();
	}

	private static IEnumerable<PropertyInfo> CopiedProperties()
		=> typeof(CiscoClientOptions)
			.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(p => p.SetMethod is { IsPublic: true } && !NotCopied.Contains(p.Name));
}
