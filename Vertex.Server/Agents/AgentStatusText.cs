// Copyright 2026 Entex Interactive

using Vertex.Core.Data;

namespace Vertex.Server.Agents
{
    /// <summary>
    /// Agent statuses as server events spell them: <c>online</c>, <c>busy</c>, <c>offline</c>, <c>disabled</c>.
    /// </summary>
    public static class AgentStatusText
    {
        public const string Online = "online";
        public const string Busy = "busy";
        public const string Offline = "offline";
        public const string Disabled = "disabled";

        public static string Of(AgentStatus status)
        {
            return status switch
            {
                AgentStatus.Busy => Busy,
                AgentStatus.Offline => Offline,
                AgentStatus.Disabled => Disabled,
                _ => Online
            };
        }

        /// <summary>
        /// The status of a connected agent.
        /// </summary>
        public static string Connected(bool enabled, bool busy)
        {
            return !enabled ? Disabled : busy ? Busy : Online;
        }
    }
}
