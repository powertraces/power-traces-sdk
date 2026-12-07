using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace PowerTraces;

/// <summary>Says which claims <c>AddUserCapture&lt;TResolver&gt;()</c> records for a request, as
/// <c>user.&lt;claim&gt;</c>. Resolved from the request's services, so it can take the app's own
/// services (a database context, a tenant lookup) in its constructor. Registered as scoped unless
/// the app registered it already.</summary>
/// <example><code>
/// public sealed class TenantUserResolver(ITenantStore tenants) : IPowerTracesUserResolver
/// {
///     public async ValueTask&lt;IEnumerable&lt;Claim&gt;?&gt; ResolveAsync(HttpContext context)
///     {
///         if (context.User.FindFirst("sub") is not { } sub) return null;
///         var tenant = await tenants.FindAsync(sub.Value);
///         return [sub, new Claim("tenant", tenant.Name)];
///     }
/// }
///
/// builder.Services.AddPowerTraces(builder.Configuration).AddUserCapture&lt;TenantUserResolver&gt;();
/// </code></example>
public interface IPowerTracesUserResolver
{
    /// <summary>The claims to record for <paramref name="context"/>, once the request has run (so
    /// after authentication). Everything returned is recorded as it is: nothing is hidden, so leave
    /// out what shouldn't be stored. <see langword="null"/> or nothing: no user is recorded. If it
    /// throws, no user is recorded for that request, and the problem is reported.</summary>
    ValueTask<IEnumerable<Claim>?> ResolveAsync(HttpContext context);
}
