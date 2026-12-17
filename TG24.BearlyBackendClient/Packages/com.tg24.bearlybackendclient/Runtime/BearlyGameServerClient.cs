// Licensed under the MIT License. See LICENSE in the project root for license information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Net.Http;
using Grpc.Core;
using Grpc.Net.Client;
using TG24.BearlyBackend.Grpc;

namespace TG24.BearlyBackendClient
{
    /// <summary>Identity returned by the backend for a redeemed join ticket.</summary>
    public sealed class RedeemedJoinTicket
    {
        public RedeemedJoinTicket(string userId, string displayName, string lobbyId)
        {
            UserId = userId;
            DisplayName = displayName;
            LobbyId = lobbyId;
        }

        public string UserId { get; }
        public string DisplayName { get; }
        public string LobbyId { get; }
    }

    /// <summary>
    /// Client for dedicated game servers. Exchanges the server's key id and secret for a
    /// short-lived access token, renews it before it expires (or after the backend rejects it),
    /// and calls RedeemJoinTicket / ReportPlayerLeft with it. The server never holds the
    /// player-token signing secret.
    /// </summary>
    public sealed class BearlyGameServerClient : IDisposable
    {
        /// <summary>Renew the token when it has less than this left.</summary>
        public static readonly TimeSpan RenewalMargin = TimeSpan.FromSeconds(60);

        private readonly GameServer.GameServerClient _client;
        private readonly string _serverId;
        private readonly string _secret;
        private readonly Func<DateTimeOffset> _now;
        private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
        private readonly IDisposable _ownedChannel;
        private readonly IDisposable _ownedHandler;

        private string _accessToken;
        private DateTimeOffset _expiresAt;

        /// <summary>Game id bound to the server key; set after the first exchange.</summary>
        public string GameId { get; private set; }

        public BearlyGameServerClient(CallInvoker callInvoker, string serverId, string secret, Func<DateTimeOffset> now = null)
        {
            if (callInvoker == null) throw new ArgumentNullException(nameof(callInvoker));
            if (string.IsNullOrWhiteSpace(serverId)) throw new ArgumentException("Game server id is required.", nameof(serverId));
            if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("Game server secret is required.", nameof(secret));

            _client = new GameServer.GameServerClient(callInvoker);
            _serverId = serverId.Trim();
            _secret = secret.Trim();
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private BearlyGameServerClient(GrpcChannel channel, YetAnotherHttpHandler handler, string serverId, string secret)
            : this(channel.CreateCallInvoker(), serverId, secret)
        {
            _ownedChannel = channel;
            _ownedHandler = handler;
        }

        /// <summary>Creates a client over HTTP/2 (YetAnotherHttpHandler) to the given endpoint.</summary>
        public static BearlyGameServerClient Create(string endpoint, string serverId, string secret)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) throw new ArgumentException("Bearly endpoint is required.", nameof(endpoint));
            var handler = new YetAnotherHttpHandler { Http2Only = true };
            var channel = GrpcChannel.ForAddress(endpoint.Trim(), new GrpcChannelOptions { HttpHandler = handler });
            return new BearlyGameServerClient(channel, handler, serverId, secret);
        }

        /// <summary>Redeems a player's join ticket. Throws RpcException if the backend rejects it.</summary>
        public async Task<RedeemedJoinTicket> RedeemJoinTicketAsync(string ticket, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentException("Join ticket is required.", nameof(ticket));

            var response = await CallWithTokenAsync(
                options => _client.RedeemJoinTicketAsync(new RedeemJoinTicketRequest { Ticket = ticket.Trim() }, options).ResponseAsync,
                cancellationToken).ConfigureAwait(false);
            return new RedeemedJoinTicket(response.UserId, response.DisplayName, response.LobbyId);
        }

        /// <summary>Reports a disconnect; returns whether the player was still a member.</summary>
        public async Task<bool> ReportPlayerLeftAsync(string lobbyId, string userId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(lobbyId)) throw new ArgumentException("Lobby id is required.", nameof(lobbyId));
            if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("User id is required.", nameof(userId));

            var response = await CallWithTokenAsync(
                options => _client.ReportPlayerLeftAsync(new ReportPlayerLeftRequest { LobbyId = lobbyId, UserId = userId }, options).ResponseAsync,
                cancellationToken).ConfigureAwait(false);
            return response.WasMember;
        }

        /// <summary>Exchanges credentials now if there is no valid token. Useful at server start to fail fast.</summary>
        public Task EnsureTokenAsync(CancellationToken cancellationToken = default)
            => GetTokenAsync(null, cancellationToken);

        private async Task<T> CallWithTokenAsync<T>(Func<CallOptions, Task<T>> call, CancellationToken cancellationToken)
        {
            var token = await GetTokenAsync(null, cancellationToken).ConfigureAwait(false);
            try
            {
                return await call(Options(token, cancellationToken)).ConfigureAwait(false);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unauthenticated)
            {
                // Token revoked or expired early: exchange once more and retry.
                token = await GetTokenAsync(token, cancellationToken).ConfigureAwait(false);
                return await call(Options(token, cancellationToken)).ConfigureAwait(false);
            }
        }

        private static CallOptions Options(string token, CancellationToken cancellationToken)
            => new CallOptions(new Metadata { { "authorization", "Bearer " + token } }, cancellationToken: cancellationToken);

        private async Task<string> GetTokenAsync(string rejectedToken, CancellationToken cancellationToken)
        {
            await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                bool stale = _accessToken == null
                    || _accessToken == rejectedToken
                    || _now() >= _expiresAt - RenewalMargin;
                if (!stale)
                    return _accessToken;

                var response = await _client.ExchangeCredentialsAsync(
                    new ExchangeCredentialsRequest { ServerId = _serverId, Secret = _secret },
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);

                _accessToken = response.AccessToken;
                _expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(response.ExpiresAtUnixMs);
                GameId = response.GameId;
                return _accessToken;
            }
            finally
            {
                _tokenLock.Release();
            }
        }

        public void Dispose()
        {
            _ownedChannel?.Dispose();
            _ownedHandler?.Dispose();
            _tokenLock.Dispose();
        }
    }
}
