using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class PublicPageOutputCachePolicyTests
{
    [Fact]
    public async Task CacheRequestAsync_EnablesCachingForAnonymousGetRequests()
    {
        IOutputCachePolicy policy = new PublicPageOutputCachePolicy(TimeSpan.FromSeconds(90));
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Get;
        var cacheContext = new OutputCacheContext { HttpContext = httpContext };

        await policy.CacheRequestAsync(cacheContext, CancellationToken.None);

        Assert.True(cacheContext.EnableOutputCaching);
        Assert.True(cacheContext.AllowCacheLookup);
        Assert.True(cacheContext.AllowCacheStorage);
        Assert.Equal(TimeSpan.FromSeconds(90), cacheContext.ResponseExpirationTimeSpan);
    }

    [Fact]
    public async Task CacheRequestAsync_DisablesCachingForAdminOperatorOrAuthRequests()
    {
        IOutputCachePolicy policy = new PublicPageOutputCachePolicy(TimeSpan.FromSeconds(90));

        // 1. Admin HttpContext item set
        var adminItemContext = new DefaultHttpContext();
        adminItemContext.Request.Method = HttpMethods.Get;
        adminItemContext.Items[AdminOperatorKeys.HttpContextItem] = true;
        var adminItemCache = new OutputCacheContext { HttpContext = adminItemContext };
        await policy.CacheRequestAsync(adminItemCache, CancellationToken.None);
        Assert.False(adminItemCache.EnableOutputCaching);

        // 2. Admin cookie present
        var adminCookieContext = new DefaultHttpContext();
        adminCookieContext.Request.Method = HttpMethods.Get;
        adminCookieContext.Request.Headers.Cookie = $"{AdminOperatorKeys.AuthCookieName}=signed-token";
        var adminCookieCache = new OutputCacheContext { HttpContext = adminCookieContext };
        await policy.CacheRequestAsync(adminCookieCache, CancellationToken.None);
        Assert.False(adminCookieCache.EnableOutputCaching);

        // 3. Authorization header present
        var authHeaderContext = new DefaultHttpContext();
        authHeaderContext.Request.Method = HttpMethods.Get;
        authHeaderContext.Request.Headers.Authorization = "Basic dXNlcjpwYXNz";
        var authHeaderCache = new OutputCacheContext { HttpContext = authHeaderContext };
        await policy.CacheRequestAsync(authHeaderCache, CancellationToken.None);
        Assert.False(authHeaderCache.EnableOutputCaching);
    }

    [Fact]
    public async Task ServeResponseAsync_PreventsStoringSetCookieOrNon200Responses()
    {
        IOutputCachePolicy policy = new PublicPageOutputCachePolicy(TimeSpan.FromSeconds(90));

        var cookieHttp = new DefaultHttpContext();
        cookieHttp.Response.StatusCode = StatusCodes.Status200OK;
        cookieHttp.Response.Headers.SetCookie = "mp_vid=abc; path=/";
        var cookieCache = new OutputCacheContext { HttpContext = cookieHttp, AllowCacheStorage = true };
        await policy.ServeResponseAsync(cookieCache, CancellationToken.None);
        Assert.False(cookieCache.AllowCacheStorage);

        var errorHttp = new DefaultHttpContext();
        errorHttp.Response.StatusCode = StatusCodes.Status500InternalServerError;
        var errorCache = new OutputCacheContext { HttpContext = errorHttp, AllowCacheStorage = true };
        await policy.ServeResponseAsync(errorCache, CancellationToken.None);
        Assert.False(errorCache.AllowCacheStorage);
    }
}
