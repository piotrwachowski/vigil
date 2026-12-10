namespace Vigil.Api;

/// <summary>
/// Logs every refused request as a security event: a 401 or 403 on any request, and any other 4xx
/// answer to a command (a request that is not GET or HEAD), such as an invalid body (400), an unknown investigation (404), a
/// refused decision or a reused id (409) or a reused Idempotency-Key (422). It records who, what and the status, never the
/// request body or query (reasons and answers are a person's words). A middleware rather than the exception
/// handler, so validation results and authorization failures, which are not exceptions, are logged the same way.
/// </summary>
public static partial class RefusedRequestLogging
{
    public static IApplicationBuilder UseRefusedRequestLogging(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Vigil.Api.RefusedRequests");
        return app.Use(async (context, next) =>
        {
            await next(context);
            var status = context.Response.StatusCode;
            if (IsRefused(context.Request.Method, status))
            {
                Refused(logger, context.Request.Method, Escaped(context.Request.Path.Value), status,
                    Escaped(context.User.Identity?.IsAuthenticated == true ? context.User.Identity.Name ?? "unknown" : "anonymous"),
                    context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? "none");
            }
        });
    }

    /// <summary>
    /// <paramref name="text"/> with every control character written as <c>\uXXXX</c>: the path is percent-decoded, so
    /// <c>%0D%0A</c> in a URL would otherwise start a forged line in a text log.
    /// </summary>
    public static string Escaped(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(char.IsControl))
        {
            return text ?? string.Empty;
        }

        var escaped = new System.Text.StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                escaped.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                escaped.Append(c);
            }
        }

        return escaped.ToString();
    }

    /// <summary>Whether a response with <paramref name="status"/> to a <paramref name="method"/> request is a refusal to log.</summary>
    public static bool IsRefused(string method, int status) =>
        status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
        || (status is >= 400 and < 500 && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method));

    [LoggerMessage(EventId = 4000, Level = LogLevel.Warning,
        Message = "Refused {Method} {Path} with {Status} for {Actor} (endpoint {Endpoint}).")]
    private static partial void Refused(ILogger logger, string method, string path, int status, string actor, string endpoint);
}
