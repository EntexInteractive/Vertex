// Copyright 2026 Entex Interactive

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace Vertex.Server.Web
{
    /// <summary>
    /// Writes a controller's responses the way the desktop app's local API does (System.Text.Json, camelCase
    /// properties, enums by their C# names such as <c>UpToDate</c>), so the web UI's types generated from that API fit
    /// the browser's answers too. The REST API for <c>vx</c> keeps the server's own camelCase enum names.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class WebJsonAttribute : ResultFilterAttribute
    {
        private static readonly SystemTextJsonOutputFormatter Formatter = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        });

        public override void OnResultExecuting(ResultExecutingContext context)
        {
            if (context.Result is ObjectResult result)
            {
                result.Formatters.Clear();
                result.Formatters.Add(Formatter);
            }
        }
    }
}
