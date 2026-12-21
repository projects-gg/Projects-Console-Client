using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MinecraftClient.ChatBots
{
    /// <summary>
    /// Version 5 of the agent bridge (docs/agent-bridge.md, "Version 5"): the server's resource packs as the game
    /// applies them, for the cloud's pack art (the <c>pack</c> event group). The client reports what the server announced,
    /// after it answered the server as before (accepted, then loaded); it never downloads a pack for this. A pack's
    /// address can carry a per-player token: it goes to the host, never to a log.
    /// </summary>
    internal static class AgentBridgePacks
    {
        /// <summary>The event's name.</summary>
        public const string EventName = "pack";

        /// <summary>Longest pack address reported, in characters.</summary>
        public const int MaxUrlLength = 2048;

        /// <summary>One <c>pack</c> event.</summary>
        /// <param name="Op"><c>push</c>, <c>pop</c> or <c>clear</c></param>
        /// <param name="Configuration">The packet came in the configuration phase (<c>cfg</c>), not in play</param>
        /// <param name="Id">The pack's id (1.20.3+); null before 1.20.3 and for <c>clear</c></param>
        /// <param name="Url">A push's address</param>
        /// <param name="Hash">A push's hash: 40 lower case hex digits, or empty</param>
        /// <param name="Forced">A push the server requires (1.17+)</param>
        internal readonly record struct PackEvent(string Op, bool Configuration, Guid? Id, string? Url = null,
            string? Hash = null, bool Forced = false);

        /// <summary>
        /// The events of a push the client answered. From 1.20.3 (<paramref name="id"/> set) one <c>push</c>. Before, a
        /// server has one pack and a push replaces it: <c>clear</c>, then <c>push</c> without an id. A push the game would
        /// refuse (an address that is not an http or https URL) changes none of its packs and gives no event. One whose
        /// address is longer than <see cref="MaxUrlLength"/> is not reported; before 1.20.3 it still replaces the pack,
        /// so its <c>clear</c> is.
        /// </summary>
        public static List<PackEvent> Push(Guid? id, string? url, string? hash, bool forced, bool configuration)
        {
            List<PackEvent> events = [];
            string? address = Address(url);
            if (address is null)
                return events;

            if (id is null)
                events.Add(new PackEvent("clear", configuration, null));
            if (address.Length <= MaxUrlLength)
                events.Add(new PackEvent("push", configuration, id, address, Hash(hash), forced));
            return events;
        }

        /// <summary>
        /// A push's id as bots get it: the server's from 1.20.3 (protocol 765, when packs got ids), none before, when a
        /// server has one pack.
        /// </summary>
        public static Guid? PushId(int protocol, Guid uuid) =>
            protocol >= Protocol.Handlers.Protocol18Handler.MC_1_20_4_Version ? uuid : null;

        /// <summary>A removal (1.20.3+): <c>pop</c> of one pack, or <c>clear</c> of every pack (<paramref name="id"/> null).</summary>
        public static PackEvent Pop(Guid? id, bool configuration) =>
            id is null ? new PackEvent("clear", configuration, null) : new PackEvent("pop", configuration, id);

        /// <summary>
        /// A push's address as the game takes it (<c>java.net.URL</c>, then only http and https): the characters up to a
        /// space at either end trimmed, an absolute http or https URL with a host. Null for anything else: the game
        /// answers such a push with a failure and keeps its packs.
        /// </summary>
        internal static string? Address(string? url)
        {
            if (url is null)
                return null;

            int start = 0;
            int end = url.Length;
            while (end > start && url[end - 1] <= ' ')
                end--;
            while (start < end && url[start] <= ' ')
                start++;
            string trimmed = url[start..end];
            return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
                   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                   && uri.Host.Length > 0
                ? trimmed
                : null;
        }

        /// <summary>The announced hash as the game reads it: 40 hex digits, lower cased; anything else is no hash (empty).</summary>
        internal static string Hash(string? hash) =>
            hash is { Length: 40 } && hash.All(char.IsAsciiHexDigit) ? hash.ToLowerInvariant() : string.Empty;

        /// <summary>Writes an event's own fields (after <c>e</c>, <c>seq</c> and <c>at</c>).</summary>
        public static void Write(Utf8JsonWriter writer, PackEvent pack)
        {
            writer.WriteString("op", pack.Op);
            writer.WriteString("phase", pack.Configuration ? "cfg" : "play");
            if (pack.Id is { } id)
                writer.WriteString("id", id.ToString("D"));
            else
                writer.WriteNull("id");
            if (pack.Op != "push")
                return;

            writer.WriteString("url", pack.Url);
            writer.WriteString("hash", pack.Hash);
            writer.WriteBoolean("forced", pack.Forced);
        }
    }
}
