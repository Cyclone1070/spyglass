using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using spyglass_backend.Configuration;
using spyglass_backend.Features.Links;
using spyglass_backend.Features.WebUtils;
using Xunit;

namespace spyglass_backend.Tests
{
    public class MegathreadServiceTests
    {
        private static ScraperRules CreateRules() =>
            new()
            {
                MegathreadUrls = new List<string> { "https://fmhy.net/test" },
                MegathreadSkipKeywords = new List<string>(),
                SearchSkipKeywords = new List<string>(),
                Categories = new List<CategoryRule>(),
                CardFindingQueries = new CardFindingQueries
                {
                    InvalidQuery = "nope",
                    ValidQueries = new Dictionary<string, string[]>()
                }
            };

        private static SearchSettings CreateSearchSettings() =>
            new()
            {
                MaxParallelism = 1,
                CacheDurationMinute = 5,
                SearchTimeoutSecond = 5
            };

        private static (
            MegathreadService Service,
            Mock<SearchLinkService> SearchLinkService
        ) CreateService(string relayUrl)
        {
            var rules = CreateRules();
            var websiteLinkService = new Mock<WebsiteLinkService>(
                MockBehavior.Loose,
                new Mock<ILogger<WebsiteLinkService>>().Object,
                new Mock<IHttpClientFactory>().Object,
                Options.Create(rules)
            );
            var searchLinkService = new Mock<SearchLinkService>(
                MockBehavior.Loose,
                new Mock<ILogger<SearchLinkService>>().Object,
                new Mock<IWebService>().Object
            );

            var websiteLink = new WebsiteLink
            {
                Title = "Blocked",
                Url = "https://blocked.example/",
                Category = "Books",
                Starred = false
            };

            websiteLinkService
                .Setup(service => service.ScrapeWebsiteLinksAsync(It.IsAny<string>()))
                .ReturnsAsync(new[] { websiteLink });

            searchLinkService
                .Setup(service =>
                    service.ScrapeSearchLinksAsync(It.IsAny<WebsiteLink>(), false)
                )
                .ThrowsAsync(
                    new HttpRequestException(
                        "Forbidden",
                        null,
                        HttpStatusCode.Forbidden
                    )
                );

            var service = new MegathreadService(
                new Mock<ILogger<MegathreadService>>().Object,
                Options.Create(rules),
                Options.Create(CreateSearchSettings()),
                new Mock<IWebService>().Object,
                websiteLinkService.Object,
                searchLinkService.Object,
                Options.Create(new ProxySettings { RelayUrl = relayUrl })
            );

            return (service, searchLinkService);
        }

        [Fact]
        public async Task ScrapeMegathreadAsync_NoProxyConfigured_DoesNotQueueForbiddenLink()
        {
            var (service, searchLinkService) = CreateService(relayUrl: "");

            var links = await service.ScrapeMegathreadAsync();

            Assert.Empty(links);
            searchLinkService.Verify(
                service =>
                    service.ScrapeSearchLinksAsync(It.IsAny<WebsiteLink>(), false),
                Times.Once
            );
            searchLinkService.Verify(
                service =>
                    service.ScrapeSearchLinksAsync(It.IsAny<WebsiteLink>(), true),
                Times.Never
            );
        }

        [Fact]
        public async Task ScrapeMegathreadAsync_ProxyConfigured_QueuesForbiddenLink()
        {
            var (service, searchLinkService) = CreateService(
                relayUrl: "http://relay.test"
            );
            searchLinkService
                .Setup(service =>
                    service.ScrapeSearchLinksAsync(It.IsAny<WebsiteLink>(), true)
                )
                .ThrowsAsync(
                    new HttpRequestException(
                        "Forbidden",
                        null,
                        HttpStatusCode.Forbidden
                    )
                );

            var links = await service.ScrapeMegathreadAsync();

            Assert.Empty(links);
            searchLinkService.Verify(
                service =>
                    service.ScrapeSearchLinksAsync(It.IsAny<WebsiteLink>(), true),
                Times.Once
            );
        }
    }
}
