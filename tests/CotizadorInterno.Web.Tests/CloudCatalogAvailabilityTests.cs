using System.Net;
using System.Reflection;
using System.Text;
using CotizadorInterno.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Abstractions;
using Xunit;

namespace CotizadorInterno.Web.Tests;

public sealed class CloudCatalogAvailabilityTests
{
    private const string ProductId = "c8016e00-4487-4ff4-8b05-6a23ac9eb6c0";

    [Fact]
    public async Task NewSelectionRestrictsAvailabilityBeforeApplyingResultLimit()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var downstream = DispatchProxy.Create<IDownstreamApi, ProductTransport>();
        var transport = (ProductTransport)downstream;
        var service = CreateService(downstream, cache);

        var result = await service.SearchProductsAsync("O'Brien", top: 12);

        var path = Uri.UnescapeDataString(Assert.Single(transport.Paths));
        Assert.Contains("$filter=statecode eq 0 and (cr07a_ishidden eq false or cr07a_ishidden eq null) and contains(cr07a_priceableitemdescription,'O''Brien')", path);
        Assert.Contains("$top=12", path);
        Assert.Equal(ProductId, Assert.Single(result).Id);
    }

    [Fact]
    public async Task ExistingProductReferenceCanStillResolveAnInactiveHiddenProduct()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var downstream = DispatchProxy.Create<IDownstreamApi, ProductTransport>();
        var transport = (ProductTransport)downstream;
        var service = CreateService(downstream, cache);
        var method = typeof(DataverseService).GetMethod("GetCalculatorProductByIdAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(service, [ProductId, new System.Security.Claims.ClaimsPrincipal(), CancellationToken.None])!;

        await task;

        var result = task.GetType().GetProperty("Result")!.GetValue(task);
        Assert.NotNull(result);
        var path = Uri.UnescapeDataString(Assert.Single(transport.Paths));
        Assert.Contains($"$filter=cr07a_precioscloudid eq {ProductId}", path);
        Assert.DoesNotContain("statecode", path);
        Assert.DoesNotContain("cr07a_ishidden", path);
    }

    private static DataverseService CreateService(IDownstreamApi downstream, IMemoryCache cache) =>
        new(downstream, new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            null!, null!, null!, cache, null!, new ConfigurationBuilder().Build(),
            Options.Create(new RhOptions()), NullLogger<DataverseService>.Instance);

    public class ProductTransport : DispatchProxy
    {
        public List<string> Paths { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IDownstreamApi.CallApiForUserAsync), targetMethod!.Name);
            var options = new DownstreamApiOptions();
            Assert.IsType<Action<DownstreamApiOptions>>(args![1])(options);
            Assert.Equal("GET", options.HttpMethod);
            Paths.Add(options.RelativePath!);
            var body = "{\"value\":[{\"cr07a_precioscloudid\":\"" + ProductId + "\",\"cr07a_priceableitemdescription\":\"Existing product\",\"statecode\":1,\"cr07a_ishidden\":true}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
