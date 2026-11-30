using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace RenzoBackend.Tests;

/// <summary>
/// An [ApiController] action without a route attribute stops the whole server at
/// startup (2026-11-30: a helper inserted under [HttpPut] took the route with it,
/// and v1.6.28's first deploy crash-looped). Caught here instead.
/// </summary>
public class ControllerRoutesTests
{
    [Fact]
    public void Every_api_action_is_attribute_routed()
    {
        var controllers = typeof(Program).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t) && t.GetCustomAttribute<ApiControllerAttribute>(true) != null)
            .ToList();
        Assert.Contains(controllers, t => t.Name == "AuthController");
        var missing = controllers
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() == null)
                .Where(m => !m.GetCustomAttributes<HttpMethodAttribute>().Any() && m.GetCustomAttribute<RouteAttribute>() == null)
                .Select(m => $"{t.Name}.{m.Name}"))
            .ToList();
        Assert.Empty(missing);
    }
}
