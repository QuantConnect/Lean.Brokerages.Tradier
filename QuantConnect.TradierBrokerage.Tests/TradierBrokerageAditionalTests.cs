/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Brokerages;
using QuantConnect.Brokerages.Tradier;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.Results;
using QuantConnect.Lean.Engine.TransactionHandlers;
using QuantConnect.Logging;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;
using QuantConnect.Tests.Engine.DataFeeds;
using QuantConnect.Util;
using RestSharp;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace QuantConnect.Tests.Brokerages.Tradier
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class TradierBrokerageAditionalTests
    {
        private const long BrokerageSideOrderId = 1234;
        private const string FinalizedOrderResponse = "{\"errors\":{\"error\":[\"order already in finalized state: filled\"]}}";
        private const string ServiceUnavailablePage = "<html><head><title>503 Service Temporarily Unavailable</title></head><body></body></html>";

        [Test]
        public void InitializesFactoryFromComposer()
        {
            using var factory = Composer.Instance.Single<IBrokerageFactory>(instance => instance.BrokerageType == typeof(TradierBrokerage));
            Assert.IsNotNull(factory);
        }

        [TestCase("2022-04-01T15:00:00", "17:00:00")]
        [TestCase("2022-04-01T20:00:00", "12:00:00")]
        [TestCase("2022-04-01T02:00:00", "6:00:00")]
        [TestCase("2022-04-01T05:00:00", "3:00:00")]
        [TestCase("2022-04-01T08:00:00", "1.00:00:00")]
        public void SubscriptionRefreshTimeout(DateTime utctime, TimeSpan expected)
        {
            var result = TradierBrokerage.GetSubscriptionRefreshTimeout(utctime);

            Assert.AreEqual(expected, result);
        }

        // Options
        [TestCase(OrderDirection.Buy, 0, SecurityType.Option, ExpectedResult = TradierOrderDirection.BuyToOpen)]
        [TestCase(OrderDirection.Buy, 100, SecurityType.Option, ExpectedResult = TradierOrderDirection.BuyToOpen)]
        [TestCase(OrderDirection.Buy, -100, SecurityType.Option, ExpectedResult = TradierOrderDirection.BuyToClose)]
        [TestCase(OrderDirection.Sell, 0, SecurityType.Option, ExpectedResult = TradierOrderDirection.SellToOpen)]
        [TestCase(OrderDirection.Sell, 100, SecurityType.Option, ExpectedResult = TradierOrderDirection.SellToClose)]
        [TestCase(OrderDirection.Sell, -100, SecurityType.Option, ExpectedResult = TradierOrderDirection.SellToOpen)]
        // IndexOptions
        [TestCase(OrderDirection.Buy, 0, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.BuyToOpen)]
        [TestCase(OrderDirection.Buy, 100, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.BuyToOpen)]
        [TestCase(OrderDirection.Buy, -100, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.BuyToClose)]
        [TestCase(OrderDirection.Sell, 0, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.SellToOpen)]
        [TestCase(OrderDirection.Sell, 100, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.SellToClose)]
        [TestCase(OrderDirection.Sell, -100, SecurityType.IndexOption, ExpectedResult = TradierOrderDirection.SellToOpen)]
        // Equities
        [TestCase(OrderDirection.Buy, 0, SecurityType.Equity, ExpectedResult = TradierOrderDirection.Buy)]
        [TestCase(OrderDirection.Buy, 100, SecurityType.Equity, ExpectedResult = TradierOrderDirection.Buy)]
        [TestCase(OrderDirection.Buy, -100, SecurityType.Equity, ExpectedResult = TradierOrderDirection.BuyToCover)]
        [TestCase(OrderDirection.Sell, 0, SecurityType.Equity, ExpectedResult = TradierOrderDirection.SellShort)]
        [TestCase(OrderDirection.Sell, 100, SecurityType.Equity, ExpectedResult = TradierOrderDirection.Sell)]
        [TestCase(OrderDirection.Sell, -100, SecurityType.Equity, ExpectedResult = TradierOrderDirection.SellShort)]
        public TradierOrderDirection ConvertsOrderDirection(OrderDirection direction, decimal holdingsQuantity, SecurityType securityType)
        {
            return TestableTradierBrokerage.ConvertDirectionPublic(direction, securityType, holdingsQuantity);
        }

        // Tradier's API can transiently serve a non-JSON body (e.g. its docs/maintenance HTML page) with a 200 status.
        // Deserialization then throws; this must be treated as a transient failure and retried, not raised as a fatal
        // error before the retry runs (see https://github.com/QuantConnect/Lean.Brokerages.Tradier/issues/45).
        [Test]
        public void RetriesTransientlyMalformedResponseInsteadOfFailing()
        {
            var htmlPage = "<!DOCTYPE html><html lang=\"en\"><head><title>Tradier API</title></head><body></body></html>";
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.SetupSequence(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(CreateResponse(htmlPage))
                .Returns(CreateResponse("{\"ok\":true}"));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 3);

            // the malformed body must not raise a fatal error before the retry, which succeeds and returns the payload
            Assert.IsEmpty(errors);
            Assert.IsNotNull(result);
            Assert.AreEqual(true, result["ok"].Value<bool>());
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Exactly(2));
        }

        [Test]
        public void RaisesErrorOnlyAfterRetriesAreExhaustedOnMalformedResponse()
        {
            var htmlPage = "<!DOCTYPE html><html><head><title>Tradier API</title></head></html>";
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse(htmlPage));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 1);

            // with max == 1: attempt 0 retries, attempt 1 exhausts retries and raises the fatal JsonError
            Assert.IsNull(result);
            Assert.AreEqual(1, errors.Count);
            Assert.AreEqual("JsonError", errors[0].Code);
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Exactly(2));
        }

        // A timed out order POST can still reach Tradier, so retrying it could place the order twice. The failure
        // doesn't stop the algorithm, TradierPlaceOrder invalidates the order and reports it
        [Test]
        public void DoesNotRetryOrderPlacement()
        {
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse("Bad Gateway", HttpStatusCode.BadGateway));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Orders, max: 3, resource: "accounts/test/orders", httpMethod: Method.POST);

            Assert.IsNull(result);
            Assert.IsEmpty(errors);
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Once);
        }

        // Tradier's gateway can transiently serve a JSON fault body (e.g. {"fault":{"faultstring":"Datastore Error"}})
        // for backend problems. Only non-retryable authentication faults may fail fast; everything else must take the
        // retry path (see https://github.com/QuantConnect/Lean.Brokerages.Tradier/issues/51).
        [Test]
        public void RetriesTransientFaultResponseInsteadOfFailing()
        {
            var faultBody = "{\"fault\":{\"faultstring\":\"Datastore Error\",\"detail\":{\"errorcode\":\"steps.servicecallout.ExecutionFailed\"}}}";
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.SetupSequence(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(CreateResponse(faultBody, HttpStatusCode.InternalServerError))
                .Returns(CreateResponse("{\"ok\":true}"));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 3);

            // the transient fault must not raise a fatal error before the retry, which succeeds and returns the payload
            Assert.IsEmpty(errors);
            Assert.IsNotNull(result);
            Assert.AreEqual(true, result["ok"].Value<bool>());
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Exactly(2));
        }

        [Test]
        public void RaisesErrorOnlyAfterRetriesAreExhaustedOnTransientFault()
        {
            var faultBody = "{\"fault\":{\"faultstring\":\"Datastore Error\",\"detail\":{\"errorcode\":\"steps.servicecallout.ExecutionFailed\"}}}";
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse(faultBody, HttpStatusCode.InternalServerError));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 1);

            // with max == 1: attempt 0 retries, attempt 1 exhausts retries and raises the fatal error
            Assert.IsNull(result);
            Assert.AreEqual(1, errors.Count);
            Assert.IsTrue(errors[0].Message.Contains("Datastore Error"));
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Exactly(2));
        }

        [TestCase("{\"fault\":{\"faultstring\":\"Invalid Access Token\",\"detail\":{\"errorcode\":\"keymanagement.service.invalid_access_token\"}}}", HttpStatusCode.Unauthorized)]
        [TestCase("{\"fault\":{\"faultstring\":\"Access Token expired\",\"detail\":{\"errorcode\":\"keymanagement.service.access_token_expired\"}}}", HttpStatusCode.InternalServerError)]
        public void FailsFastOnAuthenticationFault(string faultBody, HttpStatusCode statusCode)
        {
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse(faultBody, statusCode));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 3);

            // authentication faults are not retryable: fail fast with a single fatal error and no retry
            Assert.IsNull(result);
            Assert.AreEqual(1, errors.Count);
            Assert.AreEqual("TradierFault", errors[0].Code);
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Once);
        }

        [Test]
        public void DoesNotRetryUnauthorizedResponse()
        {
            var errors = new List<BrokerageMessageEvent>();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse("Unauthorized Account: VA00000000", HttpStatusCode.Unauthorized));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 3, resource: "accounts/VA00000000/balances");

            Assert.IsNull(result);
            Assert.AreEqual(1, errors.Count);
            Assert.AreEqual("Unauthorized", errors[0].Code);
            Assert.AreEqual("Tradier returned Unauthorized for GET accounts/VA00000000/balances. Response: Unauthorized Account: VA00000000", errors[0].Message);
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Once);
        }

        [Test]
        public void DoesNotBlockOtherRequestsWhileRetrying()
        {
            var errors = new List<BrokerageMessageEvent>();
            var firstAttemptSent = new ManualResetEventSlim(false);
            var restClient = new Mock<IRestClient>();
            // the order request fails with a 500 on its first attempt and succeeds on the retry
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource == "accounts/orders")))
                .Returns(() =>
                {
                    if (firstAttemptSent.IsSet)
                    {
                        return CreateResponse("{\"ok\":true}");
                    }
                    firstAttemptSent.Set();
                    return CreateResponse("Internal Server Error", HttpStatusCode.InternalServerError);
                });
            // the account request succeeds right away
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource == "user/profile")))
                .Returns(CreateResponse("{\"ok\":true}"));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, errors);
            var orderRequest = Task.Run(() => InvokeExecute<JObject>(brokerage, TradierApiRequestType.Orders, max: 1, resource: "accounts/orders"));
            Assert.IsTrue(firstAttemptSent.Wait(TimeSpan.FromSeconds(5)), "the order request never sent its first attempt");

            // the order request is now sleeping before its retry; the account request must not wait for it
            var accountRequest = Task.Run(() => InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 1));
            Assert.IsTrue(accountRequest.Wait(TimeSpan.FromSeconds(1)), "the account request waited on the retrying order request");
            Assert.AreEqual(true, accountRequest.Result["ok"].Value<bool>());

            Assert.IsTrue(orderRequest.Wait(TimeSpan.FromSeconds(10)), "the order request never completed its retry");
            Assert.AreEqual(true, orderRequest.Result["ok"].Value<bool>());
            Assert.IsEmpty(errors);
        }

        // Live version of the test above, against the Tradier sandbox. Costs three sandbox requests and about four seconds.
        [Test, Explicit("Requires Tradier sandbox credentials"), NonParallelizable]
        public void DoesNotBlockOtherRequestsWhileRetryingLive()
        {
            using var brokerage = CreateLiveBrokerage();
            var rejectedResource = $"accounts/{TradierBrokerageFactory.Configuration.AccountId}/does-not-exist";
            var firstAttemptSent = SignalFirstResponse(brokerage, rejectedResource);

            // Tradier rejects the path, so Execute sleeps 3 s before its single retry
            var stopwatch = Stopwatch.StartNew();
            var rejectedRequest = Task.Run(() => InvokeExecute<JObject>(brokerage, TradierApiRequestType.Orders, max: 1, resource: rejectedResource));
            Assert.IsTrue(firstAttemptSent.Wait(TimeSpan.FromSeconds(5)), "the rejected request never sent its first attempt");

            // the account request must not wait for that sleep
            var accountRequest = Task.Run(brokerage.GetCashBalance);
            Assert.IsTrue(accountRequest.Wait(TimeSpan.FromSeconds(1.5)), "the account request waited on the retrying rejected request");
            Assert.IsNotNull(accountRequest.Result);

            Assert.IsTrue(rejectedRequest.Wait(TimeSpan.FromSeconds(15)), "the rejected request never completed its retry");
            Assert.IsTrue(stopwatch.Elapsed >= TimeSpan.FromSeconds(3), "the rejected request did not go through the retry sleep");
        }

        // one order per symbol, because the plugin allows only one open order per symbol
        private static readonly string[] BurstTickers =
        {
            "AAPL", "MSFT", "AMZN", "GOOGL", "GOOG", "META", "NVDA", "TSLA", "JPM", "JNJ", "V", "PG", "UNH", "HD", "MA", "XOM",
            "BAC", "PFE", "ABBV", "KO", "PEP", "CSCO", "CVX", "TMO", "AVGO", "COST", "MRK", "WMT", "DIS", "ABT", "ACN", "ADBE",
            "CRM", "DHR", "MCD", "NKE", "NFLX", "LLY", "VZ", "T", "INTC", "CMCSA", "WFC", "ORCL", "QCOM", "TXN", "AMD", "HON",
            "UNP", "PM", "LOW", "IBM", "AMGN", "CAT", "GS", "MS", "BLK", "SBUX", "INTU", "GE", "RTX", "BA", "DE", "LMT", "SPGI",
            "AXP", "BKNG", "GILD", "MDT", "ADP", "MDLZ", "TJX", "C", "CVS", "SCHW", "MMM", "USB", "CB", "ELV", "BMY", "PLD",
            "SO", "DUK", "NEE", "MO", "TGT", "CL", "PYPL", "AMAT", "ISRG", "ADI", "REGN", "VRTX", "ZTS", "PGR", "BDX", "CI",
            "MU", "LRCX", "F", "GM", "UBER", "ABNB", "PLTR", "KHC", "GIS", "EBAY", "MAR", "HLT"
        };

        // Sends 100 limit orders to the real API at the same time, far below the market so nothing fills, then cancels them.
        // Tradier allows 60 trading requests per minute and the plugin stays a bit below that: the first batch goes out at once and the rest wait for free slots,
        // with no 429 and no duplicate orders. Costs about 200 trading requests and 2 to 3 minutes.
        [Test, Explicit("Places and cancels 100 orders in the Tradier sandbox"), NonParallelizable]
        public void PlacesOrderBurstWithinTradingRateLimit()
        {
            var orderProvider = new OrderProvider();
            var securityProvider = new SecurityProvider();
            using var brokerage = CreateLiveBrokerage(orderProvider, securityProvider);
            var messages = new ConcurrentBag<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Add(e);

            var quotes = brokerage.GetQuotes(BurstTickers.ToList()).Where(x => x.Last > 0).Take(100).ToList();
            Assert.AreEqual(100, quotes.Count, "not enough quoted symbols for the burst");
            var orders = quotes.Select(quote => new LimitOrder(Symbol.Create(quote.Symbol, SecurityType.Equity, Market.USA), 1,
                Math.Max(0.01m, Math.Round(quote.Last / 2, 2)), DateTime.UtcNow, properties: new OrderProperties { TimeInForce = TimeInForce.Day })).ToList();
            orders.ForEach(orderProvider.Add);
            // create the securities up front, the test security provider is not thread safe
            orders.ForEach(order => securityProvider.GetSecurity(order.Symbol));

            // orders left open on these symbols by earlier runs do not count
            var openBefore = brokerage.GetOpenOrders().Count(x => orders.Any(o => o.Symbol == x.Symbol));

            var stopwatch = Stopwatch.StartNew();
            var placements = orders.Select(order => Task.Run(() => (Order: order, Placed: brokerage.PlaceOrder(order), ReturnedAt: stopwatch.Elapsed))).ToArray();
            Assert.IsTrue(Task.WaitAll(placements, TimeSpan.FromMinutes(3)), "placing 100 orders did not finish in 3 minutes");
            var results = placements.Select(x => x.Result).OrderBy(x => x.ReturnedAt).ToList();
            var placed = results.Where(x => x.Placed).Select(x => x.Order).ToList();
            var longestWait = Enumerable.Range(1, results.Count - 1).Select(i => (Request: i + 1, Wait: results[i].ReturnedAt - results[i - 1].ReturnedAt)).OrderByDescending(x => x.Wait).First();
            Log.Trace($"PlacesOrderBurstWithinTradingRateLimit(): placed {placed.Count}/100 in {stopwatch.Elapsed}; " +
                $"request 1 returned at {results[0].ReturnedAt}, 100 at {results[^1].ReturnedAt}; longest wait {longestWait.Wait} before request {longestWait.Request}; " +
                $"message codes: {string.Join(", ", messages.Select(x => x.Code).Distinct())}");

            // what Tradier holds for these orders, before the clean up
            var brokerIds = placed.SelectMany(x => x.BrokerId).ToList();
            var openOrders = brokerage.GetOpenOrders();
            var openById = openOrders.Count(x => x.BrokerId.Any(brokerIds.Contains));
            var openBySymbol = openOrders.Count(x => orders.Any(o => o.Symbol == x.Symbol));

            var cancels = placed.Select(order => Task.Run(() => brokerage.CancelOrder(order))).ToArray();
            Assert.IsTrue(Task.WaitAll(cancels, TimeSpan.FromMinutes(3)), "cancelling the orders did not finish in 3 minutes");
            Log.Trace($"PlacesOrderBurstWithinTradingRateLimit(): cancelled {cancels.Count(x => x.Result)}/{placed.Count} in {stopwatch.Elapsed}");

            Assert.IsEmpty(messages.Where(x => x.Code == "TooManyRequests"), "Tradier answered 429 during the burst");
            Assert.AreEqual(100, placed.Count, "not every order was placed: " + string.Join(" | ", messages.Where(x => x.Type != BrokerageMessageType.Information).Select(x => x.Message).Take(5)));
            Assert.AreEqual(100, brokerIds.Distinct().Count(), "duplicate broker ids");
            Assert.AreEqual(100, openById, "Tradier did not show every placed order as open");
            Assert.AreEqual(openBefore + 100, openBySymbol, "Tradier shows extra orders on the burst symbols, possible duplicates");
            Assert.AreEqual(100, cancels.Count(x => x.Result), "not every order was cancelled");
        }

        [Explicit("Places a buy order on the configured Tradier account and attempts to cancel it. Use paper mode to avoid real trades."), NonParallelizable]
        [TestCase(SecurityType.Equity)]
        [TestCase(SecurityType.Option)]
        public void PlaceOrderWhenTickerHasShareClassSubmitsOrder(SecurityType securityType)
        {
            // Arrange
            var orderProvider = new OrderProvider();
            var securityProvider = new SecurityProvider();
            using var brokerage = CreateLiveBrokerage(orderProvider, securityProvider);
            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);
            using var invalidEvent = new ManualResetEvent(false);
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                if (events.Any(x => x.Status == OrderStatus.Invalid))
                {
                    invalidEvent.Set();
                }
            };
            var symbol = Symbol.Create("BRK.B", SecurityType.Equity, Market.USA);
            var underlyingPrice = brokerage.GetQuotes(["BRK/B"]).Single().Last;
            var limitPrice = Math.Round(underlyingPrice / 2, 2);
            if (securityType == SecurityType.Option)
            {
                symbol = brokerage.LookupSymbols(Symbol.CreateCanonicalOption(symbol), false)
                    .Where(x => x.ID.OptionRight == OptionRight.Call && x.ID.Date > DateTime.UtcNow.AddDays(30))
                    .OrderBy(x => x.ID.Date)
                    .ThenBy(x => Math.Abs(x.ID.StrikePrice - underlyingPrice))
                    .First();
                limitPrice = 0.05m;
            }
            var order = new LimitOrder(symbol, 1, limitPrice, DateTime.UtcNow, properties: new OrderProperties { TimeInForce = TimeInForce.Day });
            orderProvider.Add(order);
            securityProvider.GetSecurity(order.Symbol);

            // Act
            var isPlaced = brokerage.PlaceOrder(order);

            // Assert
            Assert.That(isPlaced, Is.True, string.Join(" | ", messages.Select(x => x.Message)));
            var isCanceled = false;
            try
            {
                Assert.That(invalidEvent.WaitOne(TimeSpan.FromSeconds(5)), Is.False, "Tradier rejected the order: " + string.Join(" | ", messages.Select(x => x.Message)));
                var tradierOrder = brokerage.GetOrder(Parse.Long(order.BrokerId.Single()));
                Log.Trace($"PlaceOrderWhenTickerHasShareClassSubmitsOrder(): Tradier lists {order.Symbol.Value} as {tradierOrder.Status} with symbol {tradierOrder.Symbol}");
                var openOrder = brokerage.GetOpenOrders().SingleOrDefault(x => x.BrokerId.SequenceEqual(order.BrokerId));
                Assert.That(openOrder?.Symbol, Is.EqualTo(symbol));
            }
            finally
            {
                isCanceled = brokerage.CancelOrder(order);
            }
            Assert.That(isCanceled, Is.True, string.Join(" | ", messages.Select(x => x.Message)));
        }

        [TestCase("<html>\r\n<head><title>502 Bad Gateway</title></head>\r\n<body>\r\n<center><h1>502 Bad Gateway</h1></center>\r\n<hr><center>nginx</center>\r\n</body>\r\n</html>", true)]
        [TestCase("<!DOCTYPE html><html><head><title>502 Bad Gateway</title></head><body></body></html>", true)]
        [TestCase("An error occurred while communicating with the backend.", false)]
        [TestCase("{\"errors\":{\"error\":\"Something bad happened\"}}", false)]
        public void ReplacesProxyHtmlPageWithActionableMessageAfterRetriesAreExhausted(string body, bool isProxyHtml)
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(body, HttpStatusCode.BadGateway));

            var brokerage = CreateBrokerageWithRestClient(restClient.Object, []);
            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Add(e);
            var result = InvokeExecute<JObject>(brokerage, TradierApiRequestType.Standard, max: 1);

            Assert.IsNull(result);
            Assert.AreEqual(1, messages.Count);
            Assert.AreEqual(BrokerageMessageType.Error, messages[0].Type);

            var message = messages[0].Message;
            Assert.AreEqual("BadGateway", messages[0].Code);
            Assert.IsTrue(message.StartsWith("Tradier returned BadGateway for GET user/profile and the request still failed after 1 retries. "), message);
            if (isProxyHtml)
            {
                Assert.IsTrue(message.Contains("Tradier's API is likely temporarily unavailable"), message);
                Assert.IsFalse(message.Contains("<html"), message);
            }
            else
            {
                Assert.IsTrue(message.Contains($"Response: {body}"), message);
            }
            restClient.Verify(x => x.Execute(It.IsAny<IRestRequest>()), Times.Exactly(2));
        }

        // A Tradier outage of a few minutes used to stop the algorithm once the fill poll ran out of retries. The poll reports
        // it as a disconnection instead, which Lean waits out, and reports the fills again once Tradier is back
        [Test]
        public void ReportsAnOutageOfTheFillPollAsADisconnection()
        {
            var tradierAvailable = false;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => tradierAvailable
                ? CreateResponse(SerializeOrders(CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m)))
                : CreateResponse(ServiceUnavailablePage, HttpStatusCode.ServiceUnavailable));

            var orderProvider = new OrderProvider();
            var order = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            order.BrokerId.Add(BrokerageSideOrderId.ToStringInvariant());
            orderProvider.Add(order);
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            InvokePrivate(brokerage, "UpdateCachedOpenOrder", BrokerageSideOrderId, CreateBrokerageSideOrder(TradierOrderStatus.Open));

            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            // the algorithm's OnBrokerageReconnect has to see the fills Tradier made during the outage
            List<object> events = [];
            brokerage.Message += (_, e) => events.Add(e.Type);
            brokerage.OrdersStatusChanged += (_, statusEvents) => events.AddRange(statusEvents.Select(x => (object)x.Status));

            InvokeCheckForFills(brokerage);

            var disconnect = messages.Single();
            Assert.AreEqual(BrokerageMessageType.Disconnect, disconnect.Type);
            Assert.AreEqual("ServiceUnavailable", disconnect.Code);
            Assert.IsTrue(disconnect.Message.Contains("Tradier's API is likely temporarily unavailable"), disconnect.Message);
            Assert.IsEmpty(orderEvents);

            tradierAvailable = true;
            InvokeCheckForFills(brokerage);
            InvokeCheckForFills(brokerage);

            Assert.AreEqual(2, messages.Count);
            Assert.AreEqual(BrokerageMessageType.Reconnect, messages[1].Type);
            var fill = orderEvents.Single();
            Assert.AreEqual(OrderStatus.Filled, fill.Status);
            Assert.AreEqual(10m, fill.FillQuantity);
            CollectionAssert.AreEqual(new object[] { BrokerageMessageType.Disconnect, OrderStatus.Filled, BrokerageMessageType.Reconnect }, events);
        }

        // The reconnection lets the algorithm act on its holdings, so it waits until a poll processed the orders Tradier returned
        [Test]
        public void ReportsTheReconnectionOnceThePollProcessedTheOrders()
        {
            var tradierAvailable = false;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => tradierAvailable
                ? CreateResponse(SerializeOrders(CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m)))
                : CreateResponse(ServiceUnavailablePage, HttpStatusCode.ServiceUnavailable));

            var order = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            order.BrokerId.Add(BrokerageSideOrderId.ToStringInvariant());
            var orderProvider = new Mock<IOrderProvider>();
            orderProvider.SetupSequence(x => x.GetOrdersByBrokerageId(BrokerageSideOrderId.ToStringInvariant()))
                .Throws(new Exception("Processing failed"))
                .Returns([order]);
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider.Object, restClient.Object);
            InvokePrivate(brokerage, "UpdateCachedOpenOrder", BrokerageSideOrderId, CreateBrokerageSideOrder(TradierOrderStatus.Open));

            List<object> events = [];
            brokerage.Message += (_, e) => events.Add(e.Type == BrokerageMessageType.Disconnect || e.Type == BrokerageMessageType.Reconnect ? e.Type : e.Code);
            brokerage.OrdersStatusChanged += (_, statusEvents) => events.AddRange(statusEvents.Select(x => (object)x.Status));

            InvokeCheckForFills(brokerage);
            tradierAvailable = true;
            InvokeCheckForFills(brokerage);

            CollectionAssert.AreEqual(new object[] { BrokerageMessageType.Disconnect, "CheckForFillsError" }, events);

            InvokeCheckForFills(brokerage);

            CollectionAssert.AreEqual(new object[] { BrokerageMessageType.Disconnect, "CheckForFillsError", OrderStatus.Filled, BrokerageMessageType.Reconnect }, events);
        }

        // Lean sends the messages of the data queue handler and of the brokerage to the same handler, so a Tradier instance used
        // only for data must not report a connection state that would cancel the shutdown of a disconnected execution brokerage
        [Test]
        public void DataQueueHandlerDoesNotReportTheConnectionState()
        {
            var tradierAvailable = false;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => tradierAvailable
                ? CreateResponse(SerializeOrders())
                : CreateResponse(ServiceUnavailablePage, HttpStatusCode.ServiceUnavailable));
            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);

            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);

            InvokeCheckForFills(brokerage);
            tradierAvailable = true;
            InvokeCheckForFills(brokerage);

            var error = messages.Single();
            Assert.AreEqual(BrokerageMessageType.Error, error.Type);
            Assert.AreEqual("ServiceUnavailable", error.Code);
        }

        // Only the fill poll, which runs one at a time, reports the connection state. A background read of the orders that
        // failed while the poll succeeded used to report a disconnection after the poll's reconnection, which Lean then
        // waited on until it stopped the algorithm, although Tradier was available
        [Test]
        public void DoesNotReportAFailedVerificationOfUnknownOrdersAsADisconnection()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            // the polls run on this thread and succeed, the verification runs in the background while Tradier is unavailable to it
            var pollThreadId = Environment.CurrentManagedThreadId;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => Environment.CurrentManagedThreadId == pollThreadId
                ? CreateResponse(SerializeOrders(brokerageSideOrder))
                : CreateResponse(ServiceUnavailablePage, HttpStatusCode.ServiceUnavailable));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            List<BrokerageMessageEvent> messages = [];
            var verificationFailed = new ManualResetEventSlim();
            brokerage.Message += (_, e) =>
            {
                lock (messages) { messages.Add(e); }
                if (e.Code == "ServiceUnavailable")
                {
                    verificationFailed.Set();
                }
            };

            InvokeCheckForFills(brokerage);

            // the verification starts two seconds after the order is flagged and retries for about 30 seconds, keep polling meanwhile
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (!verificationFailed.Wait(TimeSpan.FromMilliseconds(500)))
            {
                Assert.Less(DateTime.UtcNow, deadline, "The verification never failed");
                InvokeCheckForFills(brokerage);
            }
            InvokeCheckForFills(brokerage);

            lock (messages)
            {
                var warning = messages.Single();
                Assert.AreEqual(BrokerageMessageType.Warning, warning.Type);
                Assert.AreEqual("ServiceUnavailable", warning.Code);
            }
        }

        // Waiting only helps while Tradier is unavailable: a client error, e.g. an account the token can't access, still stops the algorithm
        [Test]
        public void ReportsAClientErrorOfTheFillPollAsAnError()
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse("Unauthorized Account: VA000000", HttpStatusCode.BadRequest));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);

            InvokeCheckForFills(brokerage);

            var error = messages.Single();
            Assert.AreEqual(BrokerageMessageType.Error, error.Type);
            Assert.AreEqual("BadRequest", error.Code);
        }

        // Initialization can't start without the open orders, so it still fails when Tradier can't return them
        [Test]
        public void FailsToGetTheOpenOrdersDuringAnOutage()
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns(() => CreateResponse(ServiceUnavailablePage, HttpStatusCode.ServiceUnavailable));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);

            Assert.IsEmpty(brokerage.GetOpenOrders());

            var error = messages.Single();
            Assert.AreEqual(BrokerageMessageType.Error, error.Type);
            Assert.AreEqual("ServiceUnavailable", error.Code);
        }

        // Orders placed in the Tradier account outside of the algorithm are offered to it through the
        // NewBrokerageOrderNotification event, so a brokerage message handler can take ownership of them
        [Test]
        public void NotifiesOrdersPlacedOutsideOfTheAlgorithm()
        {
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider);

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            Order notifiedOrder = null;
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                notifiedOrder = e.Order;
                // this is what the transaction handler does when the algorithm accepts the order: it assigns the Lean id
                orderProvider.Add(e.Order);
            };

            Assert.AreEqual(BrokerageSideOrderResult.Tracked,
                InvokeHandleBrokerageSideOrder(brokerage, CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m)));

            Assert.IsNotNull(notifiedOrder);
            Assert.AreEqual(OrderType.Market, notifiedOrder.Type);
            Assert.AreEqual("SPY", notifiedOrder.Symbol.Value);
            Assert.AreEqual(10m, notifiedOrder.Quantity);
            Assert.AreEqual(BrokerageSideOrderId.ToStringInvariant(), notifiedOrder.BrokerId.Single());

            // the order is first reported as submitted and then the fill it already had when we found it is emitted
            Assert.AreEqual(2, orderEvents.Count);
            Assert.AreEqual(OrderStatus.Submitted, orderEvents[0].Status);
            Assert.AreEqual(OrderStatus.Filled, orderEvents[1].Status);
            Assert.AreEqual(10m, orderEvents[1].FillQuantity);
            Assert.AreEqual(123.45m, orderEvents[1].FillPrice);
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        [Test]
        public void TracksOpenOrdersPlacedOutsideOfTheAlgorithmForFutureFills()
        {
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider);

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            brokerage.NewBrokerageOrderNotification += (_, e) => orderProvider.Add(e.Order);

            Assert.AreEqual(BrokerageSideOrderResult.Tracked, InvokeHandleBrokerageSideOrder(brokerage, CreateBrokerageSideOrder(TradierOrderStatus.Open)));

            // the order is still open, so it's only reported as submitted, no fill event yet
            Assert.AreEqual(1, orderEvents.Count);
            Assert.AreEqual(OrderStatus.Submitted, orderEvents[0].Status);

            // and it's cached so the regular fill detection picks up its fills from now on
            Assert.IsTrue(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // Lean only applies the fills of fill events, so the executed part of an order that closed without
        // filling has to be reported on its own before the final status
        [TestCase(TradierOrderStatus.Canceled, OrderStatus.Canceled)]
        [TestCase(TradierOrderStatus.Expired, OrderStatus.Invalid)]
        public void ReportsThePartialFillOfClosedOrdersPlacedOutsideOfTheAlgorithm(TradierOrderStatus status, OrderStatus expectedFinalStatus)
        {
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider);

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            brokerage.NewBrokerageOrderNotification += (_, e) => orderProvider.Add(e.Order);

            Assert.AreEqual(BrokerageSideOrderResult.Tracked,
                InvokeHandleBrokerageSideOrder(brokerage, CreateBrokerageSideOrder(status, quantityExecuted: 4m)));

            Assert.AreEqual(3, orderEvents.Count);
            Assert.AreEqual(OrderStatus.Submitted, orderEvents[0].Status);
            Assert.AreEqual(OrderStatus.PartiallyFilled, orderEvents[1].Status);
            Assert.AreEqual(4m, orderEvents[1].FillQuantity);
            Assert.AreEqual(123.45m, orderEvents[1].FillPrice);
            Assert.AreEqual(expectedFinalStatus, orderEvents[2].Status);
            Assert.AreEqual(0m, orderEvents[2].FillQuantity);
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // Not accepting the order is what the default brokerage message handler does, it's left untracked
        [Test]
        public void DoesNotTrackOrdersPlacedOutsideOfTheAlgorithmWhenTheyAreNotAccepted()
        {
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider());

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var notified = false;
            // the default brokerage message handler ignores these orders, leaving the Lean order id unset
            brokerage.NewBrokerageOrderNotification += (_, e) => notified = true;

            Assert.AreEqual(BrokerageSideOrderResult.NotAccepted,
                InvokeHandleBrokerageSideOrder(brokerage, CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m)));

            Assert.IsTrue(notified);
            Assert.IsEmpty(orderEvents);
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // Orders with legs aren't supported yet, so they're never offered to the algorithm: the multileg only order types
        // and the classes that hold several orders as legs, which would otherwise convert to a single order
        [TestCase(TradierOrderType.Credit, TradierOrderClass.Multileg)]
        [TestCase(TradierOrderType.Debit, TradierOrderClass.Multileg)]
        [TestCase(TradierOrderType.Even, TradierOrderClass.Multileg)]
        [TestCase(TradierOrderType.Market, TradierOrderClass.Multileg)]
        [TestCase(TradierOrderType.Limit, TradierOrderClass.Combo)]
        [TestCase(TradierOrderType.Limit, TradierOrderClass.Oto)]
        [TestCase(TradierOrderType.Limit, TradierOrderClass.Oco)]
        [TestCase(TradierOrderType.Limit, TradierOrderClass.Otoco)]
        public void ReportsUnsupportedOrdersAsUnprocessable(TradierOrderType type, TradierOrderClass orderClass)
        {
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider());

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var notified = false;
            brokerage.NewBrokerageOrderNotification += (_, e) => notified = true;

            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open, type: type, orderClass: orderClass);
            Assert.AreEqual(BrokerageSideOrderResult.Unprocessable, InvokeHandleBrokerageSideOrder(brokerage, brokerageSideOrder));

            Assert.IsFalse(notified);
            Assert.IsEmpty(orderEvents);
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // An unknown class failed the whole orders response, so a single such order in the account broke the fill polling
        [TestCase("oto", TradierOrderClass.Oto)]
        [TestCase("oco", TradierOrderClass.Oco)]
        [TestCase("otoco", TradierOrderClass.Otoco)]
        public void DeserializesOrdersOfEveryClass(string orderClass, TradierOrderClass expected)
        {
            var json = $$$"""
                {"orders":{"order":[{"id":{{{BrokerageSideOrderId}}},"status":"open","class":"{{{orderClass}}}","num_legs":2,
                "leg":[{"id":1,"type":"limit","symbol":"SPY","side":"buy","quantity":1.0,"status":"open","duration":"day","price":1.0,"class":"equity"},
                {"id":2,"type":"stop","symbol":"SPY","side":"sell","quantity":1.0,"status":"open","duration":"day","stop_price":0.5,"class":"equity"}]}]}}
                """;

            var orders = JsonConvert.DeserializeObject<TradierOrdersContainer>(json).Orders.Orders;

            Assert.AreEqual(1, orders.Count);
            Assert.AreEqual(expected, orders[0].Class);
        }

        // Declining the order is a valid outcome, so the algorithm keeps running without a message, like with the other
        // brokerages. The id is marked as verified, else every poll would offer the order to the algorithm again
        [Test]
        public void IgnoresOrdersPlacedOutsideOfTheAlgorithmThatItDoesNotAccept()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(brokerageSideOrder)));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);

            var notifications = 0;
            brokerage.NewBrokerageOrderNotification += (_, e) => Interlocked.Increment(ref notifications);

            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => { lock (messages) { messages.Add(e); } };

            InvokeCheckForFills(brokerage);

            var verifiedOrderIDs = GetPrivateField<FixedSizeHashQueue<long>>(typeof(TradierBrokerage), brokerage, "_verifiedUnknownTradierOrderIDs");
            Assert.IsTrue(SpinWait.SpinUntil(() => verifiedOrderIDs.Contains(BrokerageSideOrderId), TimeSpan.FromSeconds(30)));
            lock (messages)
            {
                Assert.IsEmpty(messages, string.Join(" | ", messages.Select(x => $"{x.Type}:{x.Code}:{x.Message}")));
            }
            Assert.AreEqual(1, notifications);

            // so the next poll neither flags it nor offers it again
            InvokeCheckForFills(brokerage);
            Assert.IsEmpty(GetPrivateField<UnknownOrderIds>(typeof(TradierBrokerage), brokerage, "_unknownTradierOrderIDs").ToHashSet());
            Assert.AreEqual(1, notifications);
        }

        // Like a declined order, an unsupported one doesn't stop the algorithm. Unlike it, it's warned about: the account
        // holds an order Lean can't see, as Alpaca does for its multi-leg orders
        [Test]
        public void WarnsAboutUnsupportedOrdersPlacedOutsideOfTheAlgorithm()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open, orderClass: TradierOrderClass.Otoco);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(brokerageSideOrder)));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);

            var notified = false;
            brokerage.NewBrokerageOrderNotification += (_, e) => notified = true;

            List<BrokerageMessageEvent> messages = [];
            var warned = new ManualResetEvent(false);
            brokerage.Message += (_, e) =>
            {
                lock (messages) { messages.Add(e); }
                if (e.Code == "UnprocessableOrderId")
                {
                    warned.Set();
                }
            };

            InvokeCheckForFills(brokerage);

            Assert.IsTrue(warned.WaitOne(TimeSpan.FromSeconds(30)),
                "The order was never reported. Messages: " + string.Join(" | ", messages.Select(x => $"{x.Type}:{x.Code}:{x.Message}")));
            lock (messages)
            {
                Assert.IsEmpty(messages.Where(x => x.Type == BrokerageMessageType.Error));
                var warning = messages.Single(x => x.Code == "UnprocessableOrderId");
                Assert.AreEqual(BrokerageMessageType.Warning, warning.Type);
                Assert.IsTrue(warning.Message.Contains(BrokerageSideOrderId.ToStringInvariant()), warning.Message);
            }
            Assert.IsFalse(notified);
        }

        // The poll can see an order we're placing before its response is back, when its id isn't on the Lean order yet,
        // so the verification waits for the placement instead of offering the algorithm its own order as an outside one
        [Test]
        public void DoesNotOfferOrdersWhileAPlacementIsInFlight()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(brokerageSideOrder)));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var notifications = 0;
            brokerage.NewBrokerageOrderNotification += (_, e) => Interlocked.Increment(ref notifications);

            SetPrivateField(typeof(TradierBrokerage), brokerage, "_pendingOrderPlacements", 1);
            var pendingOrderIDs = GetPrivateField<UnknownOrderIds>(typeof(TradierBrokerage), brokerage, "_unknownTradierOrderIDs");
            InvokeCheckForFills(brokerage);
            Assert.IsNotEmpty(pendingOrderIDs.ToHashSet());

            // the verification task ends without offering the order and leaves its id unverified for the next poll
            Assert.IsTrue(SpinWait.SpinUntil(() => pendingOrderIDs.ToHashSet().Count == 0, TimeSpan.FromSeconds(30)));
            Assert.AreEqual(0, notifications);
            var verifiedOrderIDs = GetPrivateField<FixedSizeHashQueue<long>>(typeof(TradierBrokerage), brokerage, "_verifiedUnknownTradierOrderIDs");
            Assert.IsFalse(verifiedOrderIDs.Contains(BrokerageSideOrderId));

            // once the placement is done the order is offered
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_pendingOrderPlacements", 0);
            InvokeCheckForFills(brokerage);
            Assert.IsTrue(SpinWait.SpinUntil(() => notifications == 1, TimeSpan.FromSeconds(30)));
        }

        // A placement can finish between the poll flagging its id and the verification running two seconds later,
        // the verification rechecks the cache so the algorithm's own order isn't offered back to it
        [Test]
        public void DoesNotOfferAnOrderCachedAfterItWasFlagged()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(brokerageSideOrder)));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var notifications = 0;
            brokerage.NewBrokerageOrderNotification += (_, e) => Interlocked.Increment(ref notifications);

            var pendingOrderIDs = GetPrivateField<UnknownOrderIds>(typeof(TradierBrokerage), brokerage, "_unknownTradierOrderIDs");
            InvokeCheckForFills(brokerage);
            Assert.IsNotEmpty(pendingOrderIDs.ToHashSet());
            // the placement completes while the verification waits
            InvokePrivate(brokerage, "UpdateCachedOpenOrder", BrokerageSideOrderId, brokerageSideOrder);

            Assert.IsTrue(SpinWait.SpinUntil(() => pendingOrderIDs.ToHashSet().Count == 0, TimeSpan.FromSeconds(30)));
            Assert.AreEqual(0, notifications);
            Assert.IsTrue(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // The ids used to be marked as verified only once the whole batch was handled, so a failure on one order had
        // the next verification offer the algorithm the orders it had already declined
        [Test]
        public void DoesNotOfferDeclinedOrdersAgainWhenALaterOneFails()
        {
            var declined = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            var failing = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            failing.Id = BrokerageSideOrderId + 1;
            // the orders have to look newer than the brokerage instance for the fill polling to flag them
            declined.TransactionDate = failing.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(declined, failing)));

            // the verification looks the ids up before and, under the fill lock, while offering the orders: fail the second lookup
            // of the second order, after the first one was already offered
            var orderProvider = new Mock<IOrderProvider>();
            orderProvider.Setup(x => x.GetOrdersByBrokerageId(declined.Id.ToStringInvariant())).Returns([]);
            orderProvider.SetupSequence(x => x.GetOrdersByBrokerageId(failing.Id.ToStringInvariant()))
                .Returns([])
                .Throws(new Exception("Verification failed"))
                .Returns([])
                .Returns([]);
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider.Object, restClient.Object);

            List<string> offered = [];
            brokerage.NewBrokerageOrderNotification += (_, e) => { lock (offered) { offered.Add(e.Order.BrokerId.Single()); } };
            var verificationFailed = new AutoResetEvent(false);
            brokerage.Message += (_, e) =>
            {
                if (e.Code == "UnknownIdResolution")
                {
                    verificationFailed.Set();
                }
            };

            InvokeCheckForFills(brokerage);
            Assert.IsTrue(verificationFailed.WaitOne(TimeSpan.FromSeconds(30)), "The verification never failed");

            var verifiedOrderIDs = GetPrivateField<FixedSizeHashQueue<long>>(typeof(TradierBrokerage), brokerage, "_verifiedUnknownTradierOrderIDs");
            Assert.IsTrue(verifiedOrderIDs.Contains(declined.Id));
            Assert.IsFalse(verifiedOrderIDs.Contains(failing.Id));

            // the failed task releases the ids once it's done, keep polling like the fill timer does until the retry verifies the other order
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!verifiedOrderIDs.Contains(failing.Id))
            {
                Assert.Less(DateTime.UtcNow, deadline, "The verification was never retried");
                InvokeCheckForFills(brokerage);
                Thread.Sleep(100);
            }
            lock (offered)
            {
                CollectionAssert.AreEqual(new[] { declined.Id.ToStringInvariant(), failing.Id.ToStringInvariant() }, offered);
            }
        }

        // Open orders the plugin can't convert used to fail the launch, they're skipped with a warning instead
        [Test]
        public void SkipsUnsupportedOpenOrdersOnLaunch()
        {
            var supported = CreateBrokerageSideOrder(TradierOrderStatus.Open, type: TradierOrderType.Limit);
            var unsupported = CreateBrokerageSideOrder(TradierOrderStatus.Open, orderClass: TradierOrderClass.Otoco);
            unsupported.Id = BrokerageSideOrderId + 1;
            // the stop price request returns no order, so its stop would be zero
            var stopWithoutPrice = CreateBrokerageSideOrder(TradierOrderStatus.Open, type: TradierOrderType.StopMarket);
            stopWithoutPrice.Id = BrokerageSideOrderId + 2;

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse(SerializeOrders(supported, unsupported, stopWithoutPrice)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => !r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse("{}"));

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_accountId", "test");
            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, e) => messages.Add(e);

            var openOrders = brokerage.GetOpenOrders();

            Assert.AreEqual(1, openOrders.Count);
            CollectionAssert.AreEqual(new[] { BrokerageSideOrderId.ToStringInvariant() }, openOrders[0].BrokerId);
            var warning = messages.Single(x => x.Code == "UnprocessableOrderId");
            Assert.AreEqual(BrokerageMessageType.Warning, warning.Type);
            Assert.IsTrue(warning.Message.Contains($"{unsupported.Id}, {stopWithoutPrice.Id}"), warning.Message);
            var cachedOpenOrders = GetCachedOpenOrders(brokerage);
            Assert.IsTrue(cachedOpenOrders.Contains(supported.Id));
            Assert.IsFalse(cachedOpenOrders.Contains(unsupported.Id));
            Assert.IsFalse(cachedOpenOrders.Contains(stopWithoutPrice.Id));
        }

        // A failed verification used to add the unknown ids back to the pending set, but a new verification task only
        // fires when that set is empty, so a single failure disabled the unknown order detection for the rest of the run
        [Test]
        public void RechecksUnknownOrderIdsAfterAFailedVerification()
        {
            var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            // the order has to look newer than the brokerage instance for the fill polling to flag it
            brokerageSideOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(() => CreateResponse(SerializeOrders(brokerageSideOrder)));

            // fail the verification: the order provider lookup is the first thing the task does
            var orderProvider = new Mock<IOrderProvider>();
            orderProvider.Setup(x => x.GetOrdersByBrokerageId(It.IsAny<string>())).Throws(new Exception("Verification failed"));
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider.Object, restClient.Object);

            List<BrokerageMessageEvent> messages = [];
            var verificationFailures = 0;
            var verificationFailed = new AutoResetEvent(false);
            brokerage.Message += (_, e) =>
            {
                lock (messages) { messages.Add(e); }
                if (e.Code == "UnknownIdResolution")
                {
                    Interlocked.Increment(ref verificationFailures);
                    verificationFailed.Set();
                }
            };

            InvokeCheckForFills(brokerage);

            // the verification runs two seconds after the order is flagged
            Assert.IsTrue(verificationFailed.WaitOne(TimeSpan.FromSeconds(30)),
                "The verification was never attempted. Messages: " + string.Join(" | ", messages.Select(x => $"{x.Type}:{x.Code}:{x.Message}")));

            // the failed task releases the ids once it's done, keep polling like the fill timer does until a new one fires
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!verificationFailed.WaitOne(TimeSpan.FromMilliseconds(100)))
            {
                Assert.Less(DateTime.UtcNow, deadline, "The verification was never retried");
                InvokeCheckForFills(brokerage);
            }
            Assert.AreEqual(2, verificationFailures);
        }

        // An order crossing zero is split in a closing and an opening part, the closing one can fill while the opening one
        // is still open. Tradier refuses to cancel the filled part, which used to stop the cancellation of the open one
        [TestCase("{\"order\":{\"id\":1002,\"status\":\"ok\"}}", HttpStatusCode.OK, true)]
        [TestCase(FinalizedOrderResponse, HttpStatusCode.BadRequest, false)]
        [TestCase("{\"fault\":{\"faultstring\":\"Invalid Access Token\"}}", HttpStatusCode.Unauthorized, false)]
        public void CancelsTheOpenPartOfAnOrderWhoseOtherPartIsFinalized(string openPartResponse, HttpStatusCode openPartStatus, bool expectedCanceled)
        {
            List<string> canceledIds = [];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns<IRestRequest>(request =>
            {
                var id = request.Resource.Split('/').Last();
                canceledIds.Add(id);
                var response = id == "1001"
                    ? CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest)
                    : CreateResponse(openPartResponse, openPartStatus);
                response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                return response;
            });

            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var order = new MarketOrder(Symbols.AAPL, -10m, DateTime.UtcNow);
            order.BrokerId.AddRange(["1001", "1002"]);

            Assert.AreEqual(expectedCanceled, brokerage.CancelOrder(order));
            CollectionAssert.AreEqual(new[] { "1001", "1002" }, canceledIds);
            // Tradier only accepted the request, the fill polling reports the cancellation once Tradier did it
            CollectionAssert.IsEmpty(orderEvents);
        }

        // Tradier accepting a cancel request doesn't mean the order stopped executing, and an order can close between two
        // polls. Lean only applies fills carried by a fill status, so what the order executed since the last poll has to be
        // reported on its own, before the final status
        [TestCase(true, TradierOrderStatus.Canceled, OrderStatus.Canceled)]
        [TestCase(false, TradierOrderStatus.Canceled, OrderStatus.Canceled)]
        [TestCase(false, TradierOrderStatus.Expired, OrderStatus.Invalid)]
        [TestCase(false, TradierOrderStatus.Rejected, OrderStatus.Invalid)]
        public void ReportsWhatAnOrderExecutedBeforeItClosed(bool cancel, TradierOrderStatus finalStatus, OrderStatus expectedFinalStatus)
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(CreateBrokerageSideOrder(finalStatus, quantityExecuted: 4m))));

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);

            if (cancel)
            {
                Assert.IsTrue(brokerage.CancelOrder(order));
                CollectionAssert.IsEmpty(orderEvents);
                Assert.IsTrue(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
            }

            InvokeCheckForFills(brokerage);

            Assert.AreEqual(2, orderEvents.Count);
            Assert.AreEqual(OrderStatus.PartiallyFilled, orderEvents[0].Status);
            Assert.AreEqual(4m, orderEvents[0].FillQuantity);
            Assert.AreEqual(123.45m, orderEvents[0].FillPrice);
            Assert.AreEqual(expectedFinalStatus, orderEvents[1].Status);
            Assert.AreEqual(0m, orderEvents[1].FillQuantity);
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        [TestCase(TradierOrderStatus.Open, 10, TradierOrderStatus.Filled, 10, new[] { OrderStatus.Filled }, new[] { 10 })]
        [TestCase(TradierOrderStatus.Submitted, 10, TradierOrderStatus.Filled, 10, new[] { OrderStatus.Filled }, new[] { 10 })]
        [TestCase(TradierOrderStatus.Open, 4, TradierOrderStatus.Filled, 10, new[] { OrderStatus.PartiallyFilled, OrderStatus.Filled }, new[] { 4, 6 })]
        [TestCase(TradierOrderStatus.Open, 4, TradierOrderStatus.PartiallyFilled, 4, new[] { OrderStatus.PartiallyFilled }, new[] { 4 })]
        [TestCase(TradierOrderStatus.Open, 4, TradierOrderStatus.Open, 4, new[] { OrderStatus.PartiallyFilled }, new[] { 4 })]
        public void CheckForFillsWhenOpenOrderHasExecutedSharesReportsThemOnFillEvents(TradierOrderStatus firstStatus,
            decimal executedWhileOpen, TradierOrderStatus nextStatus, decimal nextExecuted,
            OrderStatus[] expectedStatuses, int[] expectedFillQuantities)
        {
            var polls = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(Interlocked.Increment(ref polls) == 1
                    ? SerializeOrders(CreateBrokerageSideOrder(firstStatus, executedWhileOpen))
                    : SerializeOrders(CreateBrokerageSideOrder(nextStatus, nextExecuted))));
            var (brokerage, _, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);

            InvokeCheckForFills(brokerage);
            InvokeCheckForFills(brokerage);

            Assert.That(orderEvents.Select(x => x.Status), Is.EqualTo(expectedStatuses));
            Assert.That(orderEvents.Select(x => x.FillQuantity), Is.EqualTo(expectedFillQuantities.Select(x => (decimal)x)));
            Assert.That(orderEvents.All(x => x.FillPrice == 123.45m), Is.True);
            Assert.That(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId), Is.EqualTo(expectedStatuses.Last() != OrderStatus.Filled));
        }

        [TestCase(0)]
        [TestCase(2)]
        public void CheckForFillsWhenListSnapshotHasFewerExecutedSharesSkipsIt(decimal regressedExecuted)
        {
            var polls = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(Interlocked.Increment(ref polls) switch
                {
                    1 => SerializeOrders(CreateBrokerageSideOrder(TradierOrderStatus.Open, 4m)),
                    2 => SerializeOrders(CreateBrokerageSideOrder(TradierOrderStatus.Open, regressedExecuted)),
                    _ => SerializeOrders(CreateBrokerageSideOrder(TradierOrderStatus.Filled, 10m))
                }));
            var (brokerage, _, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);

            InvokeCheckForFills(brokerage);
            InvokeCheckForFills(brokerage);
            InvokeCheckForFills(brokerage);

            Assert.That(orderEvents.Select(x => x.Status), Is.EqualTo(new[] { OrderStatus.PartiallyFilled, OrderStatus.Filled }));
            Assert.That(orderEvents.Select(x => x.FillQuantity), Is.EqualTo(new[] { 4m, 6m }));
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        [TestCase(4, TradierOrderStatus.PartiallyFilled, OrderStatus.PartiallyFilled, true)]
        [TestCase(10, TradierOrderStatus.Filled, OrderStatus.Filled, false)]
        public void CheckForFillsWhenIndividualFetchHasExecutedSharesWhileOpenReportsThemOnFillEvents(decimal executed,
            TradierOrderStatus catchUpStatus, OrderStatus expectedStatus, bool expectedCached)
        {
            var listPolls = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse(Interlocked.Increment(ref listPolls) == 1
                    ? "{\"orders\":\"null\"}"
                    : SerializeOrders(CreateBrokerageSideOrder(catchUpStatus, executed))));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(CreateBrokerageSideOrder(TradierOrderStatus.Open, executed))}}}"));
            var (brokerage, _, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);

            InvokeCheckForFills(brokerage);
            WaitForTheFetchesToEnd(brokerage);
            InvokeCheckForFills(brokerage);

            Assert.That(orderEvents.Select(x => x.Status), Is.EqualTo(new[] { expectedStatus }));
            Assert.That(orderEvents.Select(x => x.FillQuantity), Is.EqualTo(new[] { executed }));
            Assert.That(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId), Is.EqualTo(expectedCached));
        }

        [TestCase(4, TradierOrderStatus.PartiallyFilled, OrderStatus.PartiallyFilled, true)]
        [TestCase(10, TradierOrderStatus.Filled, OrderStatus.Filled, false)]
        public void HandleBrokerageSideOrderWhenOpenOrderHasExecutedSharesReportsThemOnFillEvents(decimal executed,
            TradierOrderStatus catchUpStatus, OrderStatus expectedFillStatus, bool expectedCached)
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(CreateBrokerageSideOrder(catchUpStatus, executed))));
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            brokerage.NewBrokerageOrderNotification += (_, e) => orderProvider.Add(e.Order);

            Assert.AreEqual(BrokerageSideOrderResult.Tracked,
                InvokeHandleBrokerageSideOrder(brokerage, CreateBrokerageSideOrder(TradierOrderStatus.Open, executed)));
            InvokeCheckForFills(brokerage);

            Assert.That(orderEvents.Select(x => x.Status), Is.EqualTo(new[] { OrderStatus.Submitted, expectedFillStatus }));
            Assert.That(orderEvents.Select(x => x.FillQuantity), Is.EqualTo(new[] { 0m, executed }));
            Assert.That(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId), Is.EqualTo(expectedCached));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CheckForFillsWhenClosingLegOfCrossZeroOrderFillsWhileOpenHandlesOpeningLeg(bool cancelBeforeFill)
        {
            var closingPart = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            closingPart.Id = 1001;
            closingPart.Quantity = 5m;
            closingPart.RemainingQuantity = 5m;
            closingPart.Direction = TradierOrderDirection.Sell;

            var placedOrderIds = new Queue<long>([closingPart.Id, 1002]);
            var polledOrders = new[] { closingPart };
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var response = CreateResponse($"{{\"order\":{{\"id\":{closingPart.Id},\"status\":\"ok\"}}}}");
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var securityProvider = GetPrivateField<ISecurityProvider>(typeof(TradierBrokerage), brokerage, "_securityProvider");
            securityProvider.GetSecurity(Symbols.SPY).Holdings.SetHoldings(100m, 5m);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var order = new MarketOrder(Symbols.SPY, -10m, DateTime.UtcNow);
            orderProvider.Add(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));
            InvokeCheckForFills(brokerage);

            if (cancelBeforeFill)
            {
                Assert.IsTrue(brokerage.CancelOrder(order));
            }

            var executedWhileOpen = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
            executedWhileOpen.Id = closingPart.Id;
            executedWhileOpen.Quantity = 5m;
            executedWhileOpen.RemainingQuantity = 0m;
            executedWhileOpen.Direction = TradierOrderDirection.Sell;
            polledOrders = [executedWhileOpen];
            InvokeCheckForFills(brokerage);

            // Closing shares are booked immediately while the opening leg waits for Tradier to confirm Filled
            CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled },
                orderEvents.Select(x => x.Status));
            CollectionAssert.AreEqual(new[] { 0m, -5m }, orderEvents.Select(x => x.FillQuantity));
            restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Once);

            var filledClosingPart = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
            filledClosingPart.Id = closingPart.Id;
            filledClosingPart.Quantity = 5m;
            filledClosingPart.RemainingQuantity = 0m;
            filledClosingPart.Direction = TradierOrderDirection.Sell;
            polledOrders = [filledClosingPart];
            InvokeCheckForFills(brokerage);

            if (cancelBeforeFill)
            {
                Thread.Sleep(500);
                restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Once);
                CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.Canceled },
                    orderEvents.Select(x => x.Status));
                CollectionAssert.AreEqual(new[] { 0m, -5m, 0m }, orderEvents.Select(x => x.FillQuantity));
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
            }
            else
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!GetCachedOpenOrders(brokerage).Contains(1002L))
                {
                    Assert.Less(DateTime.UtcNow, deadline, "The opening part was never placed");
                    Thread.Sleep(50);
                }
                restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Exactly(2));
                CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled },
                    orderEvents.Select(x => x.Status));
                CollectionAssert.AreEqual(new[] { 0m, -5m }, orderEvents.Select(x => x.FillQuantity));
                Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(closingPart.Id));
            }
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void CheckForFillsWhenClosingLegFillsWhileOpenDuringCancelWaitsForFilled(bool cancelAccepted,
            bool missingFromOrdersList)
        {
            var closingPart = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            closingPart.Id = 1001;
            closingPart.Quantity = 5m;
            closingPart.RemainingQuantity = 5m;
            closingPart.Direction = TradierOrderDirection.Sell;

            var openingPart = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            openingPart.Id = 1002;
            openingPart.Quantity = 5m;
            openingPart.RemainingQuantity = 5m;
            openingPart.Direction = TradierOrderDirection.SellShort;

            var placedOrderIds = new Queue<long>([closingPart.Id, openingPart.Id]);
            var polledOrders = new[] { closingPart };
            var fetchedOrder = closingPart;
            using var deleteStarted = new ManualResetEventSlim(false);
            using var releaseDelete = new ManualResetEventSlim(false);
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse(polledOrders == null ? "{\"orders\":\"null\"}" : SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith($"/orders/{closingPart.Id}"))))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(fetchedOrder)}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith($"/orders/{openingPart.Id}"))))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(openingPart)}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    deleteStarted.Set();
                    releaseDelete.Wait(TimeSpan.FromSeconds(10));
                    var response = cancelAccepted
                        ? CreateResponse($"{{\"order\":{{\"id\":{closingPart.Id},\"status\":\"ok\"}}}}")
                        : CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest);
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var securityProvider = GetPrivateField<ISecurityProvider>(typeof(TradierBrokerage), brokerage, "_securityProvider");
            securityProvider.GetSecurity(Symbols.SPY).Holdings.SetHoldings(100m, 5m);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var order = new MarketOrder(Symbols.SPY, -10m, DateTime.UtcNow);
            orderProvider.Add(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));
            InvokeCheckForFills(brokerage);

            var cancelTask = Task.Run(() => brokerage.CancelOrder(order));
            try
            {
                Assert.IsTrue(deleteStarted.Wait(TimeSpan.FromSeconds(10)), "The cancel request never started");

                var duringCancel = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
                duringCancel.Id = closingPart.Id;
                duringCancel.Quantity = 5m;
                duringCancel.RemainingQuantity = 0m;
                duringCancel.Direction = TradierOrderDirection.Sell;
                if (missingFromOrdersList)
                {
                    polledOrders = null;
                    fetchedOrder = duringCancel;
                }
                else
                {
                    polledOrders = [duringCancel];
                }
                InvokeCheckForFills(brokerage);
                if (missingFromOrdersList)
                {
                    WaitForTheFetchesToEnd(brokerage);
                }

                // Closing execution is booked immediately while the opening leg waits for Filled
                CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled },
                    orderEvents.Select(x => x.Status));
                CollectionAssert.AreEqual(new[] { 0m, -5m }, orderEvents.Select(x => x.FillQuantity));
                restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Once);
            }
            finally
            {
                releaseDelete.Set();
            }

            Assert.That(cancelTask.GetAwaiter().GetResult(), Is.EqualTo(cancelAccepted));

            var filledClosingPart = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
            filledClosingPart.Id = closingPart.Id;
            filledClosingPart.Quantity = 5m;
            filledClosingPart.RemainingQuantity = 0m;
            filledClosingPart.Direction = TradierOrderDirection.Sell;
            if (missingFromOrdersList)
            {
                polledOrders = null;
                fetchedOrder = filledClosingPart;
            }
            else
            {
                polledOrders = [filledClosingPart];
            }
            InvokeCheckForFills(brokerage);
            if (missingFromOrdersList)
            {
                WaitForTheFetchesToEnd(brokerage);
            }

            if (cancelAccepted)
            {
                Thread.Sleep(500);
                restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Once);
                CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.Canceled },
                    orderEvents.Select(x => x.Status));
                CollectionAssert.AreEqual(new[] { 0m, -5m, 0m }, orderEvents.Select(x => x.FillQuantity));
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
            }
            else
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!GetCachedOpenOrders(brokerage).Contains(openingPart.Id))
                {
                    Assert.Less(DateTime.UtcNow, deadline, "The opening part was never placed");
                    Thread.Sleep(50);
                }
                restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Exactly(2));
                CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled },
                    orderEvents.Select(x => x.Status));
                CollectionAssert.AreEqual(new[] { 0m, -5m }, orderEvents.Select(x => x.FillQuantity));
                Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(closingPart.Id));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CancelStartingDuringGetOrderFeeCoordinatesWithOpeningLegDecision(bool cancelAccepted)
        {
            TestGlobals.Initialize();
            const long closingOrderId = 1001;
            const long openingOrderId = 1002;
            var placedOrderIds = new Queue<long>([closingOrderId, openingOrderId]);
            var postedOrders = new ConcurrentQueue<(string Side, decimal Quantity)>();
            var openExecuted = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
            openExecuted.Id = closingOrderId;
            openExecuted.Quantity = 5m;
            openExecuted.RemainingQuantity = 0m;
            openExecuted.Direction = TradierOrderDirection.Sell;
            var polledOrders = new[] { openExecuted };

            using var feeEntered = new ManualResetEventSlim(false);
            using var releaseFee = new ManualResetEventSlim(false);
            using var deleteStarted = new ManualResetEventSlim(false);
            using var releaseDelete = new ManualResetEventSlim(false);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    var side = request.Parameters.Single(p => p.Name == "side").Value.ToString();
                    var quantity = Convert.ToDecimal(request.Parameters.Single(p => p.Name == "quantity").Value);
                    postedOrders.Enqueue((side, quantity));
                    return CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    deleteStarted.Set();
                    releaseDelete.Wait(TimeSpan.FromSeconds(10));
                    var response = cancelAccepted
                        ? CreateResponse($"{{\"order\":{{\"id\":{closingOrderId},\"status\":\"ok\"}}}}")
                        : CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest);
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            security.Holdings.SetHoldings(123.45m, 5m);
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var brokerageEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    brokerageEvents.Enqueue(orderEvent);
                }
            };

            var transactionHandler = new BrokerageTransactionHandler();
            transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(transactionHandler);
            try
            {
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);

                var ticket = algorithm.MarketOrder(security.Symbol, -10m);
                Assert.That(ticket.SubmitRequest.Status, Is.EqualTo(OrderRequestStatus.Processed), ticket.SubmitRequest.Response.ToString());
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));

                security.SetFeeModel(new GatedFeeModel(feeEntered, releaseFee));
                var pollTask = Task.Run(() => InvokeCheckForFills(brokerage));
                try
                {
                    Assert.IsTrue(feeEntered.Wait(TimeSpan.FromSeconds(10)), "GetOrderFee was never entered");

                    ticket.Cancel();
                    Assert.IsTrue(deleteStarted.Wait(TimeSpan.FromSeconds(10)), "DELETE was never started");

                    releaseFee.Set();
                    pollTask.GetAwaiter().GetResult();

                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                    Assert.That(postedOrders.Count, Is.EqualTo(1));
                }
                finally
                {
                    releaseFee.Set();
                    releaseDelete.Set();
                }

                var expectedCancelStatus = cancelAccepted ? OrderRequestStatus.Processed : OrderRequestStatus.Error;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (ticket.CancelRequest.Status != expectedCancelStatus)
                {
                    Assert.Less(DateTime.UtcNow, deadline, $"Cancel request never reached {expectedCancelStatus}; actual: {ticket.CancelRequest.Status}");
                    Thread.Sleep(20);
                }

                var filledClosing = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
                filledClosing.Id = closingOrderId;
                filledClosing.Quantity = 5m;
                filledClosing.RemainingQuantity = 0m;
                filledClosing.Direction = TradierOrderDirection.Sell;
                polledOrders = [filledClosing];
                InvokeCheckForFills(brokerage);

                if (cancelAccepted)
                {
                    Thread.Sleep(500);
                    Assert.IsTrue(ticket.CancelRequest.Response.IsSuccess);
                    Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, -5m), (OrderStatus.Canceled, 0m) }));
                    Assert.That(transactionHandler.GetOrderById(ticket.OrderId).Status, Is.EqualTo(OrderStatus.Canceled));
                    Assert.That(ticket.QuantityFilled, Is.EqualTo(-5m));
                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                    Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                }
                else
                {
                    Assert.IsTrue(ticket.CancelRequest.Response.IsError);
                    deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!GetCachedOpenOrders(brokerage).Contains(openingOrderId))
                    {
                        Assert.Less(DateTime.UtcNow, deadline, "The opening part was never placed");
                        Thread.Sleep(20);
                    }
                    Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m), ("sell_short", 5m) }));
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, -5m) }));
                    Assert.That(transactionHandler.GetOrderById(ticket.OrderId).Status, Is.EqualTo(OrderStatus.PartiallyFilled));
                    Assert.That(ticket.QuantityFilled, Is.EqualTo(-5m));
                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                    Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(closingOrderId));
                }
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(false, TradierOrderStatus.Filled)]
        [TestCase(false, TradierOrderStatus.Open)]
        [TestCase(true, TradierOrderStatus.Open)]
        public void ReplacementOrderReadsBookedClosingFillBeforeSelectingSide(bool cancelAccepted, TradierOrderStatus statusDuringCancel)
        {
            TestGlobals.Initialize();
            const long closingOrderId = 1001;
            var nextOrderId = closingOrderId;
            var postedOrders = new ConcurrentQueue<(string Side, decimal Quantity)>();
            var duringCancel = CreateBrokerageSideOrder(statusDuringCancel, quantityExecuted: 5m);
            duringCancel.Id = closingOrderId;
            duringCancel.Quantity = 5m;
            duringCancel.RemainingQuantity = 0m;
            duringCancel.Direction = TradierOrderDirection.Sell;
            var polledOrders = new[] { duringCancel };

            using var deleteStarted = new ManualResetEventSlim(false);
            using var releaseDelete = new ManualResetEventSlim(false);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    var side = request.Parameters.Single(p => p.Name == "side").Value.ToString();
                    var quantity = Convert.ToDecimal(request.Parameters.Single(p => p.Name == "quantity").Value);
                    postedOrders.Enqueue((side, quantity));
                    var id = Interlocked.Increment(ref nextOrderId) - 1;
                    return CreateResponse($"{{\"order\":{{\"id\":{id},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    deleteStarted.Set();
                    releaseDelete.Wait(TimeSpan.FromSeconds(10));
                    var response = cancelAccepted
                        ? CreateResponse($"{{\"order\":{{\"id\":{closingOrderId},\"status\":\"ok\"}}}}")
                        : CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest);
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            security.Holdings.SetHoldings(123.45m, 5m);
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var brokerageEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    brokerageEvents.Enqueue(orderEvent);
                }
            };

            var transactionHandler = new BrokerageTransactionHandler();
            transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(transactionHandler);
            try
            {
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);

                var crossZeroTicket = algorithm.MarketOrder(security.Symbol, -10m);
                Assert.That(crossZeroTicket.SubmitRequest.Status, Is.EqualTo(OrderRequestStatus.Processed), crossZeroTicket.SubmitRequest.Response.ToString());
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));

                var replacementTicket = algorithm.MarketOrder(security.Symbol, -2m, asynchronous: true);
                try
                {
                    Assert.IsTrue(deleteStarted.Wait(TimeSpan.FromSeconds(10)), "Automatic DELETE was never started");

                    InvokeCheckForFills(brokerage);

                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                    if (statusDuringCancel == TradierOrderStatus.Open)
                    {
                        Assert.That(postedOrders.Count, Is.EqualTo(1));
                    }
                }
                finally
                {
                    releaseDelete.Set();
                }

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (replacementTicket.SubmitRequest.Status != OrderRequestStatus.Processed)
                {
                    Assert.Less(DateTime.UtcNow, deadline, "Replacement order was never submitted");
                    Thread.Sleep(20);
                }

                // Before any subsequent poll, the replacement order saw flat holdings and selected sell_short
                Assert.IsTrue(replacementTicket.SubmitRequest.Response.IsSuccess);
                Assert.That(postedOrders.ToArray(), Has.One.EqualTo(("sell_short", 2m)));
                Assert.That(postedOrders.ToArray(), Has.None.EqualTo(("sell", 2m)));

                var filledClosing = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
                filledClosing.Id = closingOrderId;
                filledClosing.Quantity = 5m;
                filledClosing.RemainingQuantity = 0m;
                filledClosing.Direction = TradierOrderDirection.Sell;
                polledOrders = [filledClosing];
                InvokeCheckForFills(brokerage);

                if (cancelAccepted)
                {
                    Thread.Sleep(500);
                    Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m), ("sell_short", 2m) }));
                    Assert.That(transactionHandler.GetOrderById(crossZeroTicket.OrderId).Status, Is.EqualTo(OrderStatus.Canceled));
                }
                else
                {
                    deadline = DateTime.UtcNow.AddSeconds(10);
                    while (postedOrders.Count < 3)
                    {
                        Assert.Less(DateTime.UtcNow, deadline, "The opening part was never placed");
                        Thread.Sleep(20);
                    }
                    Assert.That(postedOrders.Count(x => x == ("sell_short", 5m)), Is.EqualTo(1));
                    Assert.That(postedOrders.Count, Is.EqualTo(3));
                }

                Assert.That(crossZeroTicket.QuantityFilled, Is.EqualTo(-5m));
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                Assert.That(brokerageEvents.Count(x => x.OrderId == crossZeroTicket.OrderId && x.Status == OrderStatus.PartiallyFilled), Is.EqualTo(1));
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CancelAfterOpenClosingFillDoesNotLeaveOpeningLegWorking(bool cancelAccepted)
        {
            TestGlobals.Initialize();
            const long closingOrderId = 1001;
            const long openingOrderId = 1002;
            var postCount = 0;
            var postedOrders = new ConcurrentQueue<(string Side, decimal Quantity)>();
            var deletedResources = new ConcurrentQueue<string>();

            var openExecutedClosing = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
            openExecutedClosing.Id = closingOrderId;
            openExecutedClosing.Quantity = 5m;
            openExecutedClosing.RemainingQuantity = 0m;
            openExecutedClosing.Direction = TradierOrderDirection.Sell;
            var polledOrders = new[] { openExecutedClosing };

            using var openingPostStarted = new ManualResetEventSlim(false);
            using var releaseOpeningPost = new ManualResetEventSlim(false);

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    var side = request.Parameters.Single(p => p.Name == "side").Value.ToString();
                    var quantity = Convert.ToDecimal(request.Parameters.Single(p => p.Name == "quantity").Value);
                    postedOrders.Enqueue((side, quantity));
                    var count = Interlocked.Increment(ref postCount);
                    if (count == 1)
                    {
                        return CreateResponse($"{{\"order\":{{\"id\":{closingOrderId},\"status\":\"ok\"}}}}");
                    }

                    openingPostStarted.Set();
                    releaseOpeningPost.Wait(TimeSpan.FromSeconds(10));
                    return CreateResponse($"{{\"order\":{{\"id\":{openingOrderId},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    deletedResources.Enqueue(request.Resource);
                    var response = cancelAccepted
                        ? CreateResponse($"{{\"order\":{{\"id\":{closingOrderId},\"status\":\"ok\"}}}}")
                        : CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest);
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            security.Holdings.SetHoldings(123.45m, 5m);
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var brokerageEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    brokerageEvents.Enqueue(orderEvent);
                }
            };

            var transactionHandler = new BrokerageTransactionHandler();
            transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(transactionHandler);
            try
            {
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);

                var ticket = algorithm.MarketOrder(security.Symbol, -10m);
                Assert.That(ticket.SubmitRequest.Status, Is.EqualTo(OrderRequestStatus.Processed), ticket.SubmitRequest.Response.ToString());
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));

                // Poll closing leg as Open with all 5 shares executed
                InvokeCheckForFills(brokerage);

                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                Assert.That(ticket.QuantityFilled, Is.EqualTo(-5m));
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));

                // Cancel after the Open poll while any opening POST reply would still be held
                ticket.Cancel();
                var expectedCancelStatus = cancelAccepted ? OrderRequestStatus.Processed : OrderRequestStatus.Error;
                var cancelDeadline = DateTime.UtcNow.AddSeconds(10);
                while (ticket.CancelRequest.Status != expectedCancelStatus)
                {
                    Assert.Less(DateTime.UtcNow, cancelDeadline,
                        $"Cancel request never reached {expectedCancelStatus}; actual: {ticket.CancelRequest.Status}");
                    Thread.Sleep(20);
                }
                Assert.That(ticket.CancelRequest.Response.IsSuccess, Is.EqualTo(cancelAccepted));

                var filledClosing = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
                filledClosing.Id = closingOrderId;
                filledClosing.Quantity = 5m;
                filledClosing.RemainingQuantity = 0m;
                filledClosing.Direction = TradierOrderDirection.Sell;
                polledOrders = [filledClosing];
                InvokeCheckForFills(brokerage);

                if (cancelAccepted)
                {
                    releaseOpeningPost.Set();
                    Thread.Sleep(500);
                    Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m) }));
                    Assert.That(deletedResources.ToArray(), Has.Length.EqualTo(1));
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, -5m), (OrderStatus.Canceled, 0m) }));
                    Assert.That(transactionHandler.GetOrderById(ticket.OrderId).Status, Is.EqualTo(OrderStatus.Canceled));
                    Assert.That(ticket.QuantityFilled, Is.EqualTo(-5m));
                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                    Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                }
                else
                {
                    Assert.IsTrue(openingPostStarted.Wait(TimeSpan.FromSeconds(10)), "The opening POST never started");
                    releaseOpeningPost.Set();

                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!GetCachedOpenOrders(brokerage).Contains(openingOrderId))
                    {
                        Assert.Less(DateTime.UtcNow, deadline, "The opening order was never cached");
                        Thread.Sleep(20);
                    }

                    Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 5m), ("sell_short", 5m) }));
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, -5m) }));

                    var openExecutedOpening = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
                    openExecutedOpening.Id = openingOrderId;
                    openExecutedOpening.Quantity = 5m;
                    openExecutedOpening.RemainingQuantity = 0m;
                    openExecutedOpening.Direction = TradierOrderDirection.SellShort;
                    polledOrders = [filledClosing, openExecutedOpening];
                    InvokeCheckForFills(brokerage);

                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.PartiallyFilled, -5m), (OrderStatus.Filled, -5m) }));
                    Assert.That(transactionHandler.GetOrderById(ticket.OrderId).Status, Is.EqualTo(OrderStatus.Filled));
                    Assert.That(ticket.QuantityFilled, Is.EqualTo(-10m));
                    Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(-5m));
                    Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                }
            }
            finally
            {
                releaseOpeningPost.Set();
                transactionHandler.Exit();
            }
        }

        [Test]
        public void GetOpenOrdersNormalizesPartiallyFilledOpenOrderSoUnchangedPollEmitsNoFill()
        {
            TestGlobals.Initialize();
            var snapshot = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 4m);
            snapshot.Quantity = 10m;
            snapshot.RemainingQuantity = 6m;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(snapshot)));

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            List<OrderEvent> brokerageEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => brokerageEvents.AddRange(events);

            var transactionHandler = new BrokerageTransactionHandler();
            transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(transactionHandler);
            try
            {
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);

                var openOrders = brokerage.GetOpenOrders();
                Assert.That(openOrders, Has.Count.EqualTo(1));
                Assert.That(openOrders[0].Status, Is.EqualTo(OrderStatus.PartiallyFilled));
                transactionHandler.AddOpenOrder(openOrders[0], algorithm);

                // Unchanged Open snapshot after startup emits nothing
                InvokeCheckForFills(brokerage);
                CollectionAssert.IsEmpty(brokerageEvents);

                // Status catching up to PartiallyFilled with no new execution emits nothing
                snapshot = CreateBrokerageSideOrder(TradierOrderStatus.PartiallyFilled, quantityExecuted: 4m);
                snapshot.Quantity = 10m;
                snapshot.RemainingQuantity = 6m;
                InvokeCheckForFills(brokerage);
                CollectionAssert.IsEmpty(brokerageEvents);

                // Final fill reports only the 6 shares executed after startup
                snapshot = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
                snapshot.Quantity = 10m;
                snapshot.RemainingQuantity = 0m;
                InvokeCheckForFills(brokerage);

                Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                    Is.EqualTo(new[] { (OrderStatus.Filled, 6m) }));
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(6m));
                Assert.That(transactionHandler.GetOrderById(openOrders[0].Id).Status, Is.EqualTo(OrderStatus.Filled));
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GetOpenOrdersExcludesFullyExecutedStartupOrderFromExternalOrderReplay(bool pollBeforeGetOpenOrders)
        {
            TestGlobals.Initialize();
            var startupOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 10m);
            startupOrder.Quantity = 10m;
            startupOrder.RemainingQuantity = 0m;
            startupOrder.TransactionDate = DateTime.UtcNow.AddHours(1);

            TradierOrder[] currentOrders = [startupOrder];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(currentOrders)));

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var messageHandler = new Mock<IBrokerageMessageHandler>();
            messageHandler.Setup(x => x.HandleOrder(It.IsAny<NewBrokerageOrderNotificationEventArgs>())).Returns(true);
            algorithm.BrokerageMessageHandler = messageHandler.Object;
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            List<OrderEvent> brokerageEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => { lock (brokerageEvents) { brokerageEvents.AddRange(events); } };
            List<string> offeredBrokerIds = [];
            brokerage.NewBrokerageOrderNotification += (_, e) => { lock (offeredBrokerIds) { offeredBrokerIds.Add(e.Order.BrokerId.Single()); } };

            var transactionHandler = new BrokerageTransactionHandler();
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);
            try
            {
                var pendingOrderIDs = GetPrivateField<UnknownOrderIds>(typeof(TradierBrokerage), brokerage, "_unknownTradierOrderIDs");
                if (pollBeforeGetOpenOrders)
                {
                    InvokeCheckForFills(brokerage);
                    Assert.That(pendingOrderIDs.ToHashSet(), Contains.Item(startupOrder.Id));
                }

                // Follow Lean's startup order: GetOpenOrders, load holdings, then initialize the transaction handler
                var openOrders = brokerage.GetOpenOrders();
                CollectionAssert.IsEmpty(openOrders);
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                security.Holdings.SetHoldings(123.45m, 10m);

                transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
                algorithm.Transactions.SetOrderProcessor(transactionHandler);

                InvokeCheckForFills(brokerage);

                var startupFilled = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
                startupFilled.Quantity = 10m;
                startupFilled.RemainingQuantity = 0m;
                startupFilled.TransactionDate = startupOrder.TransactionDate;
                currentOrders = [startupFilled];
                InvokeCheckForFills(brokerage);

                if (pollBeforeGetOpenOrders)
                {
                    Assert.IsTrue(SpinWait.SpinUntil(() => pendingOrderIDs.ToHashSet().Count == 0, TimeSpan.FromSeconds(30)),
                        "Queued unknown-order verification never completed");
                }
                else
                {
                    Assert.IsEmpty(pendingOrderIDs.ToHashSet());
                }

                lock (offeredBrokerIds)
                {
                    CollectionAssert.IsEmpty(offeredBrokerIds);
                }
                lock (brokerageEvents)
                {
                    CollectionAssert.IsEmpty(brokerageEvents);
                }
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(10m));

                // A genuinely new external order placed after startup is still offered and booked
                var newExternalOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 5m);
                newExternalOrder.Id = startupOrder.Id + 1;
                newExternalOrder.Quantity = 5m;
                newExternalOrder.RemainingQuantity = 0m;
                newExternalOrder.TransactionDate = DateTime.UtcNow.AddHours(1);
                currentOrders = [startupFilled, newExternalOrder];
                InvokeCheckForFills(brokerage);

                Assert.IsTrue(SpinWait.SpinUntil(() => algorithm.Portfolio[security.Symbol].Quantity == 15m && pendingOrderIDs.ToHashSet().Count == 0,
                        TimeSpan.FromSeconds(30)),
                    $"Expected portfolio quantity 15 after accepting new external order, actual {algorithm.Portfolio[security.Symbol].Quantity}");
                lock (offeredBrokerIds)
                {
                    CollectionAssert.AreEqual(new[] { newExternalOrder.Id.ToStringInvariant() }, offeredBrokerIds);
                }
                lock (brokerageEvents)
                {
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Submitted, 0m), (OrderStatus.Filled, 5m) }));
                }
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(0)]
        [TestCase(4)]
        public void RestoredStartupOrderExecutedWhileOpenBeforeInitializeClosesWhenFilled(decimal initialExecuted)
        {
            TestGlobals.Initialize();
            const long sellOrderId = BrokerageSideOrderId + 1;
            var postedOrders = new ConcurrentQueue<(string Side, decimal Quantity)>();
            var nextPostedId = sellOrderId;

            var snapshot = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: initialExecuted);
            snapshot.Quantity = 10m;
            snapshot.RemainingQuantity = 10m - initialExecuted;
            TradierOrder[] currentOrders = [snapshot];

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(currentOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    var side = request.Parameters.Single(p => p.Name == "side").Value.ToString();
                    var quantity = Convert.ToDecimal(request.Parameters.Single(p => p.Name == "quantity").Value);
                    postedOrders.Enqueue((side, quantity));
                    var id = Interlocked.Increment(ref nextPostedId) - 1;
                    return CreateResponse($"{{\"order\":{{\"id\":{id},\"status\":\"ok\"}}}}");
                });

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetBrokerageModel(new TradierBrokerageModel(AccountType.Margin));
            algorithm.DefaultOrderProperties.TimeInForce = TimeInForce.Day;
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var transactionHandler = new BrokerageTransactionHandler();
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);
            try
            {
                // Restore open order before Initialize subscribes to OrdersStatusChanged
                var openOrders = brokerage.GetOpenOrders();
                Assert.That(openOrders, Has.Count.EqualTo(1));
                transactionHandler.AddOpenOrder(openOrders[0], algorithm);
                var restoredOrderId = openOrders[0].Id;

                // Poll sees full execution while Tradier still reports Open, before Initialize subscribes
                var executedWhileOpen = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 10m);
                executedWhileOpen.Quantity = 10m;
                executedWhileOpen.RemainingQuantity = 0m;
                currentOrders = [executedWhileOpen];
                InvokeCheckForFills(brokerage);

                // Load startup holdings, subscribe order events via Initialize, then let Tradier's status catch up to Filled
                security.Holdings.SetHoldings(123.45m, 10m);
                List<OrderEvent> brokerageEvents = [];
                brokerage.OrdersStatusChanged += (_, events) => { lock (brokerageEvents) { brokerageEvents.AddRange(events); } };
                transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
                algorithm.Transactions.SetOrderProcessor(transactionHandler);

                var filledStartupOrder = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
                filledStartupOrder.Quantity = 10m;
                filledStartupOrder.RemainingQuantity = 0m;
                currentOrders = [filledStartupOrder];
                InvokeCheckForFills(brokerage);
                InvokeCheckForFills(brokerage);

                Assert.That(transactionHandler.GetOrderById(restoredOrderId).Status, Is.EqualTo(OrderStatus.Filled));
                Assert.That(transactionHandler.GetOpenOrders(), Is.Empty);
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(10m));
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                lock (brokerageEvents)
                {
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.Filled, 0m) }));
                }

                // Liquidate should sell only the 10 held shares without counting the closed startup buy as pending
                var liquidateTickets = algorithm.Liquidate(security.Symbol, asynchronous: true);
                Assert.That(liquidateTickets, Has.Count.EqualTo(1));
                var sellTicket = liquidateTickets[0];
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (sellTicket.SubmitRequest.Status != OrderRequestStatus.Processed)
                {
                    Assert.Less(DateTime.UtcNow, deadline, "Liquidate sell order was never processed");
                    Thread.Sleep(20);
                }
                Assert.That(sellTicket.Quantity, Is.EqualTo(-10m));
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 10m) }));

                var filledSell = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
                filledSell.Id = sellOrderId;
                filledSell.Direction = TradierOrderDirection.Sell;
                filledSell.Quantity = 10m;
                filledSell.RemainingQuantity = 0m;
                currentOrders = [filledStartupOrder, filledSell];
                InvokeCheckForFills(brokerage);

                Thread.Sleep(200);
                Assert.That(postedOrders.ToArray(), Is.EqualTo(new[] { ("sell", 10m) }));
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(0m));
                Assert.That(transactionHandler.GetOpenOrders(), Is.Empty);
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(0)]
        [TestCase(4)]
        public void RestoredStartupOrderExecutedWhileOpenAfterInitializeAppliesFillAndClosesWhenFilled(decimal initialExecuted)
        {
            TestGlobals.Initialize();
            var snapshot = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: initialExecuted);
            snapshot.Quantity = 10m;
            snapshot.RemainingQuantity = 10m - initialExecuted;
            TradierOrder[] currentOrders = [snapshot];

            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(currentOrders)));

            var algorithm = new AlgorithmStub();
            algorithm.SetLiveMode(true);
            algorithm.SetBrokerageModel(new TradierBrokerageModel(AccountType.Margin));
            algorithm.DefaultOrderProperties.TimeInForce = TimeInForce.Day;
            algorithm.SetDateTime(new DateTime(2026, 12, 17, 15, 0, 0));
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new TradeBar(algorithm.UtcTime, security.Symbol, 123.45m, 123.45m, 123.45m, 123.45m, 100));
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var transactionHandler = new BrokerageTransactionHandler();
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);
            try
            {
                var openOrders = brokerage.GetOpenOrders();
                Assert.That(openOrders, Has.Count.EqualTo(1));
                transactionHandler.AddOpenOrder(openOrders[0], algorithm);
                var restoredOrderId = openOrders[0].Id;

                if (initialExecuted > 0)
                {
                    security.Holdings.SetHoldings(123.45m, initialExecuted);
                }

                List<OrderEvent> brokerageEvents = [];
                brokerage.OrdersStatusChanged += (_, events) => { lock (brokerageEvents) { brokerageEvents.AddRange(events); } };
                transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
                algorithm.Transactions.SetOrderProcessor(transactionHandler);

                var executedWhileOpen = CreateBrokerageSideOrder(TradierOrderStatus.Open, quantityExecuted: 10m);
                executedWhileOpen.Quantity = 10m;
                executedWhileOpen.RemainingQuantity = 0m;
                currentOrders = [executedWhileOpen];
                InvokeCheckForFills(brokerage);

                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(10m));

                var filledOrder = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 10m);
                filledOrder.Quantity = 10m;
                filledOrder.RemainingQuantity = 0m;
                currentOrders = [filledOrder];
                InvokeCheckForFills(brokerage);
                InvokeCheckForFills(brokerage);

                Assert.That(transactionHandler.GetOrderById(restoredOrderId).Status, Is.EqualTo(OrderStatus.Filled));
                Assert.That(transactionHandler.GetOpenOrders(), Is.Empty);
                Assert.That(algorithm.Portfolio[security.Symbol].Quantity, Is.EqualTo(10m));
                Assert.IsEmpty(GetCachedOpenOrders(brokerage));
                lock (brokerageEvents)
                {
                    Assert.That(brokerageEvents.Select(x => (x.Status, x.FillQuantity)).ToArray(),
                        Is.EqualTo(new[] { (OrderStatus.PartiallyFilled, 10m - initialExecuted), (OrderStatus.Filled, 0m) }));
                }
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        [TestCase(10, TradierOrderDirection.Buy, new[] { TradierOrderStatus.Open, TradierOrderStatus.Filled }, new[] { 10, 10 })]
        [TestCase(10, TradierOrderDirection.Buy, new[] { TradierOrderStatus.Open, TradierOrderStatus.Filled }, new[] { 4, 10 })]
        [TestCase(10, TradierOrderDirection.Buy, new[] { TradierOrderStatus.Open, TradierOrderStatus.Open, TradierOrderStatus.Filled }, new[] { 4, 0, 10 })]
        [TestCase(-1, TradierOrderDirection.SellShort, new[] { TradierOrderStatus.Open, TradierOrderStatus.Filled }, new[] { 1, 1 })]
        public void CheckForFillsAppliesEveryExecutedShareToPortfolioThroughTransactionHandler(decimal orderQuantity,
            TradierOrderDirection direction, TradierOrderStatus[] statuses, int[] executedQuantities)
        {
            TestGlobals.Initialize();
            var absoluteQuantity = Math.Abs(orderQuantity);
            var pollIndex = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() =>
                {
                    var index = Math.Min(Interlocked.Increment(ref pollIndex) - 1, statuses.Length - 1);
                    var executed = (decimal)executedQuantities[index];
                    var snapshot = CreateBrokerageSideOrder(statuses[index], executed);
                    snapshot.Direction = direction;
                    snapshot.Quantity = absoluteQuantity;
                    snapshot.RemainingQuantity = absoluteQuantity - executed;
                    return CreateResponse(SerializeOrders(snapshot));
                });

            var algorithm = new AlgorithmStub();
            algorithm.SetCash(100000m);
            var security = algorithm.AddEquity("SPY");
            security.SetMarketPrice(new Tick(DateTime.UtcNow, Symbols.SPY, 123.45m, 123.45m, 123.45m));
            algorithm.SetFinishedWarmingUp();

            var brokerage = CreateBrokerageWithOrderTracking(null, restClient.Object);
            var transactionHandler = new BrokerageTransactionHandler();
            using var filledEvent = new ManualResetEventSlim(false);
            transactionHandler.Initialize(algorithm, brokerage, new BacktestingResultHandler());
            algorithm.Transactions.SetOrderProcessor(transactionHandler);
            try
            {
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", transactionHandler);
                SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", algorithm.Portfolio);

                var order = new MarketOrder(Symbols.SPY, orderQuantity, DateTime.UtcNow) { Status = OrderStatus.Submitted };
                order.BrokerId.Add(BrokerageSideOrderId.ToStringInvariant());
                transactionHandler.AddOpenOrder(order, algorithm);
                transactionHandler.NewOrderEvent += (_, e) =>
                {
                    if (e.OrderId == order.Id && e.Status == OrderStatus.Filled)
                    {
                        filledEvent.Set();
                    }
                };

                var initialSnapshot = CreateBrokerageSideOrder(TradierOrderStatus.Open, 0m);
                initialSnapshot.Direction = direction;
                initialSnapshot.Quantity = absoluteQuantity;
                initialSnapshot.RemainingQuantity = absoluteQuantity;
                InvokePrivate(brokerage, "UpdateCachedOpenOrder", BrokerageSideOrderId, initialSnapshot);

                for (var i = 0; i < statuses.Length; i++)
                {
                    InvokeCheckForFills(brokerage);
                }

                Assert.IsTrue(filledEvent.Wait(TimeSpan.FromSeconds(10)), "The order never reached Filled");
                Assert.That(transactionHandler.GetOrderById(order.Id).Status, Is.EqualTo(OrderStatus.Filled));
                Assert.That(algorithm.Portfolio[Symbols.SPY].Quantity, Is.EqualTo(orderQuantity));
                Assert.That(transactionHandler.GetOrderTicket(order.Id).QuantityFilled, Is.EqualTo(orderQuantity));
            }
            finally
            {
                transactionHandler.Exit();
            }
        }

        // An order missing from the orders list is fetched on its own. The order of an accepted cancel has to report its
        // cancellation that way too, else it stays pending in Lean
        [Test]
        public void ReportsTheCancellationOfAnOrderMissingFromTheOrdersList()
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse("{\"orders\":\"null\"}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(CreateBrokerageSideOrder(TradierOrderStatus.Canceled))}}}"));

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            Assert.IsTrue(brokerage.CancelOrder(order));

            InvokeCheckForFills(brokerage);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId))
            {
                Assert.Less(DateTime.UtcNow, deadline, "The order was never fetched");
                Thread.Sleep(50);
            }
            CollectionAssert.AreEqual(new[] { OrderStatus.Canceled }, orderEvents.Select(x => x.Status));
        }

        // An empty response for an order fetched on its own holds no order: it mustn't take the place of the cached one, nor
        // report anything, even for the order of an accepted cancel
        [Test]
        public void IgnoresAnEmptyResponseForAnOrderMissingFromTheOrdersList()
        {
            var fetched = new ManualResetEventSlim(false);
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse("{\"orders\":\"null\"}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() =>
                {
                    fetched.Set();
                    return CreateResponse("{\"order\":null}");
                });

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            List<BrokerageMessageEvent> messages = [];
            brokerage.Message += (_, message) => messages.Add(message);
            Assert.IsTrue(brokerage.CancelOrder(order));

            InvokeCheckForFills(brokerage);

            Assert.IsTrue(fetched.Wait(TimeSpan.FromSeconds(10)), "The order was never fetched");
            WaitForTheFetchesToEnd(brokerage);
            CollectionAssert.IsEmpty(orderEvents);
            CollectionAssert.IsEmpty(messages.Where(x => x.Type != BrokerageMessageType.Information));
            Assert.IsTrue(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // An order fetched on its own is compared with the cached one before it's cached, so a fill it carries is reported
        [TestCase(false, TradierOrderStatus.PartiallyFilled, new[] { OrderStatus.PartiallyFilled })]
        [TestCase(true, TradierOrderStatus.PartiallyFilled, new[] { OrderStatus.PartiallyFilled })]
        [TestCase(false, TradierOrderStatus.Filled, new[] { OrderStatus.Filled })]
        [TestCase(true, TradierOrderStatus.Canceled, new[] { OrderStatus.PartiallyFilled, OrderStatus.Canceled })]
        public void ReportsTheFillOfAnOrderMissingFromTheOrdersList(bool cancel, TradierOrderStatus fetchedStatus, OrderStatus[] expectedStatuses)
        {
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse("{\"orders\":\"null\"}"));
            var executed = fetchedStatus == TradierOrderStatus.Filled ? 10m : 4m;
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(CreateBrokerageSideOrder(fetchedStatus, executed))}}}"));

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            if (cancel)
            {
                Assert.IsTrue(brokerage.CancelOrder(order));
            }

            InvokeCheckForFills(brokerage);
            WaitForTheFetchesToEnd(brokerage);

            CollectionAssert.AreEqual(expectedStatuses, orderEvents.Select(x => x.Status));
            Assert.AreEqual(executed, orderEvents[0].FillQuantity);
            Assert.AreEqual(fetchedStatus == TradierOrderStatus.PartiallyFilled, GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // The orders list can show the order again while its own fetch is in flight. The fetch then mustn't report again what
        // the regular poll reported, nor bring back an older state of the order
        [TestCase(TradierOrderStatus.Filled, 10, TradierOrderStatus.Filled, 10, new[] { OrderStatus.Filled }, false)]
        [TestCase(TradierOrderStatus.Canceled, 4, TradierOrderStatus.Canceled, 4, new[] { OrderStatus.PartiallyFilled, OrderStatus.Canceled }, false)]
        [TestCase(TradierOrderStatus.PartiallyFilled, 4, TradierOrderStatus.Open, 0, new[] { OrderStatus.PartiallyFilled }, true)]
        public void ReportsAnOrderOnceWhenThePollAndItsOwnFetchOverlap(TradierOrderStatus listedStatus, decimal listedExecuted,
            TradierOrderStatus fetchedStatus, decimal fetchedExecuted, OrderStatus[] expectedStatuses, bool expectedCached)
        {
            var listRequests = 0;
            var fetchStarted = new ManualResetEventSlim(false);
            var releaseFetch = new ManualResetEventSlim(false);
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse(Interlocked.Increment(ref listRequests) == 1
                    ? "{\"orders\":\"null\"}"
                    : SerializeOrders(CreateBrokerageSideOrder(listedStatus, listedExecuted))));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() =>
                {
                    fetchStarted.Set();
                    releaseFetch.Wait(TimeSpan.FromSeconds(10));
                    return CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(CreateBrokerageSideOrder(fetchedStatus, fetchedExecuted))}}}");
                });

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            Assert.IsTrue(brokerage.CancelOrder(order));

            InvokeCheckForFills(brokerage);
            Assert.IsTrue(fetchStarted.Wait(TimeSpan.FromSeconds(10)), "The order was never fetched");
            InvokeCheckForFills(brokerage);
            releaseFetch.Set();
            WaitForTheFetchesToEnd(brokerage);

            CollectionAssert.AreEqual(expectedStatuses, orderEvents.Select(x => x.Status));
            Assert.AreEqual(listedExecuted, orderEvents.Sum(x => x.FillQuantity));
            Assert.AreEqual(expectedCached, GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
            if (expectedCached)
            {
                var cachedOrder = GetCachedOpenOrders(brokerage)[BrokerageSideOrderId];
                Assert.AreEqual(listedExecuted, ((TradierOrder)cachedOrder.GetType().GetField("Order").GetValue(cachedOrder)).QuantityExecuted);
            }
        }

        // The fetch can see the order canceled before Tradier answers the cancel request, its cancellation is still reported
        [Test]
        public void ReportsTheCancellationAnOrderFetchReturnsBeforeTheCancelRequestIsAnswered()
        {
            TradierBrokerage brokerage = null;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() =>
                {
                    InvokeCheckForFills(brokerage);
                    WaitForTheFetchesToEnd(brokerage);
                    return CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET && r.Resource.EndsWith("/orders"))))
                .Returns(() => CreateResponse("{\"orders\":\"null\"}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Resource.EndsWith($"/orders/{BrokerageSideOrderId}") && r.Method == Method.GET)))
                .Returns(() => CreateResponse($"{{\"order\":{JsonConvert.SerializeObject(CreateBrokerageSideOrder(TradierOrderStatus.Canceled))}}}"));

            var (createdBrokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            brokerage = createdBrokerage;
            Assert.IsTrue(brokerage.CancelOrder(order));

            CollectionAssert.AreEqual(new[] { OrderStatus.Canceled }, orderEvents.Select(x => x.Status));
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(BrokerageSideOrderId));
        }

        // Tradier accepted the cancel of the order, so it isn't active any more: updating it sends nothing
        [TestCase(true)]
        [TestCase(false)]
        public void DoesNotUpdateAnOrderWhoseCancelWasAccepted(bool cancelAccepted)
        {
            var updateRequests = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.PUT)))
                .Returns(() =>
                {
                    updateRequests++;
                    return CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}");
                });

            var (brokerage, order, orderEvents) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            if (cancelAccepted)
            {
                Assert.IsTrue(brokerage.CancelOrder(order));
            }

            Assert.AreEqual(!cancelAccepted, brokerage.UpdateOrder(order));
            Assert.AreEqual(cancelAccepted ? 0 : 1, updateRequests);
            CollectionAssert.AreEqual(cancelAccepted ? Array.Empty<OrderStatus>() : new[] { OrderStatus.UpdateSubmitted },
                orderEvents.Select(x => x.Status));
        }

        // The order of an accepted cancel stays cached until the fill polling sees it canceled, a new order for the same
        // symbol mustn't cancel it again
        [TestCase(true)]
        [TestCase(false)]
        public void CancelsTheOutstandingOrderOfTheSymbolUnlessItsCancelWasAccepted(bool cancelAccepted)
        {
            var cancelRequests = 0;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns(() =>
                {
                    cancelRequests++;
                    return CreateResponse($"{{\"order\":{{\"id\":{BrokerageSideOrderId},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse("{\"order\":{\"id\":1235,\"status\":\"ok\"}}"));

            var (brokerage, order, _) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            if (cancelAccepted)
            {
                Assert.IsTrue(brokerage.CancelOrder(order));
            }

            Assert.IsTrue(brokerage.PlaceOrder(new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow)));
            // either the cancel of the order or placing the new one cancels it, never both
            Assert.AreEqual(1, cancelRequests);
        }

        // An order crossing zero is placed as a closing and an opening Tradier order. Once the closing one filled, canceling
        // the opening one has to report what it executed before Tradier canceled it
        [Test]
        public void ReportsWhatTheOpeningPartOfAnOrderCrossingZeroExecutedBeforeItsCancel()
        {
            var closingPart = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
            closingPart.Id = 1001;
            closingPart.Quantity = 5m;
            closingPart.RemainingQuantity = 0m;
            closingPart.Direction = TradierOrderDirection.Sell;
            var openingPart = CreateBrokerageSideOrder(TradierOrderStatus.Canceled, quantityExecuted: 3m);
            openingPart.Id = 1002;
            openingPart.Quantity = 5m;
            openingPart.RemainingQuantity = 2m;
            openingPart.Direction = TradierOrderDirection.SellShort;

            var placedOrderIds = new Queue<long>([closingPart.Id, openingPart.Id]);
            var polledOrders = new[] { closingPart };
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var response = request.Resource.EndsWith($"/{closingPart.Id}")
                        ? CreateResponse(FinalizedOrderResponse, HttpStatusCode.BadRequest)
                        : CreateResponse($"{{\"order\":{{\"id\":{openingPart.Id},\"status\":\"ok\"}}}}");
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var securityProvider = GetPrivateField<ISecurityProvider>(typeof(TradierBrokerage), brokerage, "_securityProvider");
            securityProvider.GetSecurity(Symbols.SPY).Holdings.SetHoldings(100m, 5m);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var order = new MarketOrder(Symbols.SPY, -10m, DateTime.UtcNow);
            orderProvider.Add(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));

            // the closing part fills, which places the opening part
            InvokeCheckForFills(brokerage);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!GetCachedOpenOrders(brokerage).Contains(openingPart.Id))
            {
                Assert.Less(DateTime.UtcNow, deadline, "The opening part was never placed");
                Thread.Sleep(50);
            }

            Assert.IsTrue(brokerage.CancelOrder(order));
            polledOrders = [closingPart, openingPart];
            InvokeCheckForFills(brokerage);

            CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.PartiallyFilled, OrderStatus.Canceled },
                orderEvents.Select(x => x.Status));
            CollectionAssert.AreEqual(new[] { 0m, -5m, -3m, 0m }, orderEvents.Select(x => x.FillQuantity));
            Assert.IsFalse(GetCachedOpenOrders(brokerage).Contains(openingPart.Id));
        }

        [Test]
        public void DropsTheOpeningPartOfAnOrderCrossingZeroWhoseClosingPartFilledAfterItsCancelWasAccepted()
        {
            var closingPart = CreateBrokerageSideOrder(TradierOrderStatus.Open);
            closingPart.Id = 1001;
            closingPart.Quantity = 5m;
            closingPart.RemainingQuantity = 5m;
            closingPart.Direction = TradierOrderDirection.Sell;

            var placedOrderIds = new Queue<long>([closingPart.Id, 1002]);
            var polledOrders = new[] { closingPart };
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders(polledOrders)));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var response = CreateResponse($"{{\"order\":{{\"id\":{closingPart.Id},\"status\":\"ok\"}}}}");
                    response.ResponseUri = new Uri($"https://api.tradier.com/v1/{request.Resource}");
                    return response;
                });

            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var securityProvider = GetPrivateField<ISecurityProvider>(typeof(TradierBrokerage), brokerage, "_securityProvider");
            securityProvider.GetSecurity(Symbols.SPY).Holdings.SetHoldings(100m, 5m);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

            var order = new MarketOrder(Symbols.SPY, -10m, DateTime.UtcNow);
            orderProvider.Add(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));
            InvokeCheckForFills(brokerage);

            // Tradier accepts the cancel, but the closing part fills before Tradier cancels it
            Assert.IsTrue(brokerage.CancelOrder(order));
            var filledClosingPart = CreateBrokerageSideOrder(TradierOrderStatus.Filled, quantityExecuted: 5m);
            filledClosingPart.Id = closingPart.Id;
            filledClosingPart.Quantity = 5m;
            filledClosingPart.RemainingQuantity = 0m;
            filledClosingPart.Direction = TradierOrderDirection.Sell;
            polledOrders = [filledClosingPart];
            InvokeCheckForFills(brokerage);

            // the opening part would be placed in the background: give it the time to show up
            Thread.Sleep(500);
            restClient.Verify(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)), Times.Once);
            CollectionAssert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.Canceled },
                orderEvents.Select(x => x.Status));
            CollectionAssert.AreEqual(new[] { 0m, -5m, 0m }, orderEvents.Select(x => x.FillQuantity));
            Assert.IsEmpty(GetCachedOpenOrders(brokerage));
        }

        // Placing an order cancels the symbol's outstanding one. The order of an accepted cancel stays cached until the fill
        // polling sees it canceled, it mustn't hide a later order that is still working
        [TestCase(false)]
        [TestCase(true)]
        public void CancelsTheWorkingOrderOfTheSymbolBehindOneBeingCanceled(bool cancelFirstOrder)
        {
            List<string> canceledIds = [];
            var placedOrderIds = new Queue<long>([1235, 1236]);
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var id = request.Resource.Split('/').Last();
                    canceledIds.Add(id);
                    return CreateResponse($"{{\"order\":{{\"id\":{id},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));

            var (brokerage, firstOrder, _) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            if (cancelFirstOrder)
            {
                Assert.IsTrue(brokerage.CancelOrder(firstOrder));
            }
            var orderProvider = GetPrivateField<IOrderProvider>(typeof(TradierBrokerage), brokerage, "_orderProvider") as OrderProvider;

            var secondOrder = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            orderProvider.Add(secondOrder);
            Assert.IsTrue(brokerage.PlaceOrder(secondOrder));
            secondOrder.Status = OrderStatus.Submitted;

            var thirdOrder = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            orderProvider.Add(thirdOrder);
            Assert.IsTrue(brokerage.PlaceOrder(thirdOrder));

            // the first order is canceled once, either on its own or by placing the second one
            CollectionAssert.AreEqual(new[] { $"{BrokerageSideOrderId}", "1235" }, canceledIds);
        }

        // Tradier lists an option order under its underlying's ticker: replacing a stock order mustn't cancel the working
        // orders of the options on it
        [TestCase(false)]
        [TestCase(true)]
        public void PlacingAnOrderLeavesTheWorkingOrdersOfOtherSecuritiesOnTheSameTicker(bool cancelStockOrder)
        {
            List<string> canceledIds = [];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var id = request.Resource.Split('/').Last();
                    canceledIds.Add(id);
                    return CreateResponse($"{{\"order\":{{\"id\":{id},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse("{\"order\":{\"id\":1237,\"status\":\"ok\"}}"));

            var (brokerage, stockOrder, _) = CreateBrokerageWithCachedOpenOrder(restClient.Object);
            if (cancelStockOrder)
            {
                Assert.IsTrue(brokerage.CancelOrder(stockOrder));
            }
            var orderProvider = GetPrivateField<IOrderProvider>(typeof(TradierBrokerage), brokerage, "_orderProvider") as OrderProvider;

            var expiry = new DateTime(2025, 06, 20);
            var contracts = new[]
            {
                (Id: 1235L, Right: OptionRight.Call, Ticker: "SPY250620C00500000"),
                (Id: 1236L, Right: OptionRight.Put, Ticker: "SPY250620P00500000")
            };
            foreach (var contract in contracts)
            {
                var option = Symbol.CreateOption(Symbols.SPY, Market.USA, OptionStyle.American, contract.Right, 500m, expiry);
                var optionOrder = new LimitOrder(option, 1m, 1m, DateTime.UtcNow) { Status = OrderStatus.Submitted };
                optionOrder.BrokerId.Add(contract.Id.ToStringInvariant());
                orderProvider.Add(optionOrder);

                var brokerageSideOrder = CreateBrokerageSideOrder(TradierOrderStatus.Open, type: TradierOrderType.Limit,
                    orderClass: TradierOrderClass.Option);
                brokerageSideOrder.Id = contract.Id;
                brokerageSideOrder.OptionSymbol = contract.Ticker;
                InvokePrivate(brokerage, "UpdateCachedOpenOrder", contract.Id, brokerageSideOrder);
            }

            var newStockOrder = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            orderProvider.Add(newStockOrder);
            Assert.IsTrue(brokerage.PlaceOrder(newStockOrder));

            // the stock order is canceled once, either on its own or by placing the new one
            CollectionAssert.AreEqual(new[] { $"{BrokerageSideOrderId}" }, canceledIds);
        }

        [TestCase("GOOGL", SecurityType.Equity, null, "GOOG", "GOOGL", "GOOGL270319C00290000")]
        [TestCase("GOOG", SecurityType.Equity, null, "GOOCV", "GOOG", "GOOG270319C00290000")]
        [TestCase("SPX", SecurityType.Index, "SPXW", "SPX", "SPX", "SPXW270319C00290000")]
        [TestCase("BRK.B", SecurityType.Equity, null, null, "BRK/B", "BRKB270319C00290000")]
        public void PlaceOrderWhenOptionIsRebuiltFromSidSendsCurrentUnderlyingTicker(string underlyingTicker, SecurityType underlyingSecurityType, string optionRoot, string sidTicker, string expectedSymbol, string expectedOptionSymbol)
        {
            // Arrange
            TestGlobals.Initialize();
            var underlying = Symbol.Create(underlyingTicker, underlyingSecurityType, Market.USA);
            var option = Symbol.CreateOption(underlying, optionRoot, Market.USA, OptionStyle.American, OptionRight.Call, 290m, new DateTime(2027, 3, 19));
            var rebuiltOption = new Symbol(option.ID, option.Value);
            Assert.That(rebuiltOption.Underlying.Value, Is.EqualTo(sidTicker ?? underlying.ID.Symbol));
            List<IRestRequest> requests = [];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    requests.Add(request);
                    return CreateResponse("{\"order\":{\"id\":1237,\"status\":\"ok\"}}");
                });
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var order = new LimitOrder(rebuiltOption, 1m, 26.75m, DateTime.UtcNow);
            orderProvider.Add(order);

            // Act
            brokerage.PlaceOrder(order);

            // Assert
            var parameters = requests.Single().Parameters.ToDictionary(x => x.Name, x => x.Value);
            Assert.That(parameters["symbol"], Is.EqualTo(expectedSymbol));
            Assert.That(parameters["option_symbol"], Is.EqualTo(expectedOptionSymbol));
        }

        [TestCase("BRK.B", "BRK/B")]
        [TestCase("SPY", "SPY")]
        public void PlaceOrderWhenSymbolIsEquitySendsBrokerageTicker(string ticker, string expectedSymbol)
        {
            // Arrange
            TestGlobals.Initialize();
            List<IRestRequest> requests = [];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns<IRestRequest>(request =>
                {
                    requests.Add(request);
                    return CreateResponse("{\"order\":{\"id\":1237,\"status\":\"ok\"}}");
                });
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var order = new LimitOrder(Symbol.Create(ticker, SecurityType.Equity, Market.USA), 1m, 26.75m, DateTime.UtcNow);
            orderProvider.Add(order);

            // Act
            brokerage.PlaceOrder(order);

            // Assert
            var parameters = requests.Single().Parameters.ToDictionary(x => x.Name, x => x.Value);
            Assert.That(parameters["symbol"], Is.EqualTo(expectedSymbol));
        }

        [Test]
        public void PlaceOrderWhenResponseHasNoOrderIdReturnsFalse()
        {
            // Arrange
            TestGlobals.Initialize();
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse("{\"order\":{\"id\":0,\"status\":\"ok\",\"partner_id\":\"partner\"}}"));
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.GET)))
                .Returns(() => CreateResponse(SerializeOrders()));
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            var order = new MarketOrder(Symbol.Create("ZZZZZZ", SecurityType.Equity, Market.USA), -1m, DateTime.UtcNow);
            orderProvider.Add(order);

            // Act
            var isPlaced = brokerage.PlaceOrder(order);

            // Assert
            CollectionAssert.AreEqual(new[] { OrderStatus.Invalid }, orderEvents.Select(x => x.Status));
            Assert.IsEmpty(GetCachedOpenOrders(brokerage));
            Assert.IsEmpty(order.BrokerId);
            Assert.IsFalse(isPlaced);
        }

        [TestCase("BRK.B")]
        [TestCase("SPY")]
        public void PlaceOrderWhenSymbolHasWorkingOrderCancelsIt(string ticker)
        {
            // Arrange
            TestGlobals.Initialize();
            List<string> canceledIds = [];
            var placedOrderIds = new Queue<long>([1235, 1236]);
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.DELETE)))
                .Returns<IRestRequest>(request =>
                {
                    var id = request.Resource.Split('/').Last();
                    canceledIds.Add(id);
                    return CreateResponse($"{{\"order\":{{\"id\":{id},\"status\":\"ok\"}}}}");
                });
            restClient.Setup(x => x.Execute(It.Is<IRestRequest>(r => r.Method == Method.POST)))
                .Returns(() => CreateResponse($"{{\"order\":{{\"id\":{placedOrderIds.Dequeue()},\"status\":\"ok\"}}}}"));
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient.Object);
            var symbol = Symbol.Create(ticker, SecurityType.Equity, Market.USA);
            var workingOrder = new LimitOrder(symbol, 1m, 26.75m, DateTime.UtcNow);
            orderProvider.Add(workingOrder);
            brokerage.PlaceOrder(workingOrder);
            workingOrder.Status = OrderStatus.Submitted;
            var order = new LimitOrder(symbol, 1m, 26.75m, DateTime.UtcNow);
            orderProvider.Add(order);

            // Act
            brokerage.PlaceOrder(order);

            // Assert
            Assert.That(canceledIds, Is.EqualTo(new[] { "1235" }));
        }

        [TestCase("SPX", 7000)]
        [TestCase("SPXW", 6950, Description = "built as Lean's downloader builds it, on an index named SPXW")]
        public void LookupSymbolsWhenUnderlyingHasSeveralRootsReturnsRequestedRoot(string ticker, int expectedStrike)
        {
            // Arrange
            var answer = """
                {"symbols":[
                    {"rootSymbol":"SPXO","options":["SPXO270115C06900000"]},
                    {"rootSymbol":"SPXW","options":["SPXW270115C06950000"]},
                    {"rootSymbol":"SPX","options":["SPX270115C07000000"]}]}
                """;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns<IRestRequest>(request =>
                CreateResponse("SPX".Equals(request.Parameters.Single(x => x.Name == "underlying").Value) ? answer : "{\"symbols\":null}"));
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var symbol = Symbol.Create(ticker, SecurityType.IndexOption, Market.USA);

            // Act
            var contracts = brokerage.LookupSymbols(symbol, includeExpired: true).ToList();

            // Assert
            var expected = Symbol.CreateOption(Symbols.SPX, ticker, Market.USA, OptionStyle.European, OptionRight.Call, expectedStrike, new DateTime(2027, 1, 15));
            Assert.That(contracts, Is.EqualTo(new[] { expected }));
        }

        [Test]
        public void LookupSymbolsWhenRootIsNotListedReturnsEmptyChain()
        {
            // Arrange
            var answer = """
                {"symbols":[
                    {"rootSymbol":"NDX","options":["NDX270115C25000000"]},
                    {"rootSymbol":"NDXP","options":["NDXP270115C25100000"]}]}
                """;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(CreateResponse(answer));
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var symbol = Symbol.Create("NQX", SecurityType.IndexOption, Market.USA);

            // Act
            var contracts = brokerage.LookupSymbols(symbol, includeExpired: true).ToList();

            // Assert
            Assert.That(contracts, Is.Empty);
        }

        [Test]
        public void LookupSymbolsWhenUnderlyingTickerChangedRequestsCurrentTicker()
        {
            // Arrange
            TestGlobals.Initialize();
            List<IRestRequest> requests = [];
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns<IRestRequest>(request =>
            {
                requests.Add(request);
                return CreateResponse("{\"symbols\":null}");
            });
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var canonical = Symbol.CreateCanonicalOption(Symbol.Create("GOOGL", SecurityType.Equity, Market.USA));
            var symbol = SymbolCache.GetSymbol(canonical.ID.ToString());
            Assert.That(symbol.Underlying.Value, Is.EqualTo("GOOG"));

            // Act
            brokerage.LookupSymbols(symbol, includeExpired: true).ToList();

            // Assert
            var parameters = requests.Single().Parameters.ToDictionary(x => x.Name, x => x.Value);
            Assert.That(parameters["underlying"], Is.EqualTo("GOOGL"));
        }

        [Test]
        public void LookupSymbolsWhenUnderlyingHasShareClassReturnsContractsOnTheUnderlying()
        {
            // Arrange
            var answer = """
                {"symbols":[
                    {"rootSymbol":"HEIA1","options":["HEIA1270115C00100000"]},
                    {"rootSymbol":"HEIA","options":["HEIA270115C00340000"]}]}
                """;
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>())).Returns(CreateResponse(answer));
            var brokerage = CreateBrokerageWithOrderTracking(new OrderProvider(), restClient.Object);
            var underlying = Symbol.Create("HEI.A", SecurityType.Equity, Market.USA);

            // Act
            var contracts = brokerage.LookupSymbols(Symbol.CreateCanonicalOption(underlying), includeExpired: true).ToList();

            // Assert
            var expected = Symbol.CreateOption(underlying, Market.USA, OptionStyle.American, OptionRight.Call, 340m, new DateTime(2027, 1, 15));
            Assert.That(contracts, Is.EqualTo(new[] { expected }));
        }

        // the orders container is only meant to be deserialized, its converter doesn't write, so wrap the orders by hand
        private static string SerializeOrders(params TradierOrder[] orders)
        {
            return $"{{\"orders\":{{\"order\":{JsonConvert.SerializeObject(orders)}}}}}";
        }

        private static TradierOrder CreateBrokerageSideOrder(TradierOrderStatus status, decimal quantityExecuted = 0m,
            TradierOrderType type = TradierOrderType.Market, TradierOrderClass orderClass = TradierOrderClass.Equity)
        {
            return new TradierOrder
            {
                Id = BrokerageSideOrderId,
                Type = type,
                Symbol = "SPY",
                Direction = TradierOrderDirection.Buy,
                Quantity = 10m,
                Status = status,
                Duration = TradierOrderDuration.Day,
                QuantityExecuted = quantityExecuted,
                RemainingQuantity = 10m - quantityExecuted,
                LastFillPrice = quantityExecuted > 0 ? 123.45m : 0m,
                AverageFillPrice = quantityExecuted > 0 ? 123.45m : 0m,
                Class = orderClass,
                TransactionDate = DateTime.UtcNow,
                CreatedDate = DateTime.UtcNow
            };
        }

        // Builds a brokerage with just the state the brokerage side order handling needs, skipping the heavy Initialize
        // (license validation, timers, streaming threads) that a full construction would trigger.
        private static TradierBrokerage CreateBrokerageWithOrderTracking(IOrderProvider orderProvider, IRestClient restClient = null)
        {
            var brokerage = restClient == null ? new TradierBrokerage() : CreateBrokerageWithRestClient(restClient, []);

            SetPrivateField(typeof(TradierBrokerage), brokerage, "_orderProvider", orderProvider);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_securityProvider", new SecurityProvider());
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_symbolMapper", new TradierSymbolMapper(_ => null));

            // the cached open orders are keyed by a private type, so let reflection create the dictionary for us
            var cachedOpenOrders = typeof(TradierBrokerage).GetField("_cachedOpenOrdersByTradierOrderID",
                BindingFlags.NonPublic | BindingFlags.Instance);
            cachedOpenOrders.SetValue(brokerage, Activator.CreateInstance(cachedOpenOrders.FieldType));

            return brokerage;
        }

        // A Lean order with an open Tradier order the fill polling tracks, which hasn't executed anything yet
        private static (TradierBrokerage, Order, List<OrderEvent>) CreateBrokerageWithCachedOpenOrder(IRestClient restClient)
        {
            var orderProvider = new OrderProvider();
            var brokerage = CreateBrokerageWithOrderTracking(orderProvider, restClient);
            var order = new MarketOrder(Symbols.SPY, 10m, DateTime.UtcNow);
            order.BrokerId.Add(BrokerageSideOrderId.ToStringInvariant());
            orderProvider.Add(order);
            InvokePrivate(brokerage, "UpdateCachedOpenOrder", BrokerageSideOrderId, CreateBrokerageSideOrder(TradierOrderStatus.Open));

            List<OrderEvent> orderEvents = [];
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            return (brokerage, order, orderEvents);
        }

        // An order fetched on its own is done once it left the reentrance guard
        private static void WaitForTheFetchesToEnd(TradierBrokerage brokerage)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (GetPrivateField<ICollection<long>>(typeof(TradierBrokerage), brokerage, "_reentranceGuardByTradierOrderID").Count > 0)
            {
                Assert.Less(DateTime.UtcNow, deadline, "The fetch never ended");
                Thread.Sleep(50);
            }
        }

        private static IDictionary GetCachedOpenOrders(TradierBrokerage brokerage)
        {
            return GetPrivateField<IDictionary>(typeof(TradierBrokerage), brokerage, "_cachedOpenOrdersByTradierOrderID");
        }

        private static BrokerageSideOrderResult InvokeHandleBrokerageSideOrder(TradierBrokerage brokerage, TradierOrder brokerageSideOrder)
        {
            return (BrokerageSideOrderResult)InvokePrivate(brokerage, "HandleBrokerageSideOrder", brokerageSideOrder);
        }

        private static IRestResponse CreateResponse(string content, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            return new RestResponse
            {
                Content = content,
                StatusCode = statusCode,
                ResponseStatus = ResponseStatus.Completed
            };
        }

        // Builds a brokerage with just the state Execute needs (rest client + rate gate), skipping the heavy Initialize
        // (license validation, timers, streaming threads) that a full construction would trigger.
        private static TradierBrokerage CreateBrokerageWithRestClient(IRestClient restClient, List<BrokerageMessageEvent> errors)
        {
            var brokerage = new TradierBrokerage();
            brokerage.Message += (_, e) =>
            {
                // OnMessage elevates NullResponse warnings to Error when the machine-local clock falls within
                // US equity market hours; ignore them so these tests are deterministic regardless of run time
                if (e.Type == BrokerageMessageType.Error && e.Code != "NullResponse")
                {
                    errors.Add(e);
                }
            };

            SetPrivateField(typeof(BaseWebsocketsBrokerage), brokerage, "_restClient", restClient);
            SetPrivateField(typeof(TradierBrokerage), brokerage, "_rateLimitNextRequest",
                new Dictionary<TradierApiRequestType, RateGate>
                {
                    { TradierApiRequestType.Standard, new RateGate(1, TimeSpan.FromMilliseconds(1)) },
                    { TradierApiRequestType.Orders, new RateGate(1, TimeSpan.FromMilliseconds(1)) },
                    { TradierApiRequestType.Data, new RateGate(1, TimeSpan.FromMilliseconds(1)) }
                });

            return brokerage;
        }

        // Builds a brokerage for the account in config.json, reading the sandbox flag the same way the factory does
        private static TradierBrokerage CreateLiveBrokerage(IOrderProvider orderProvider = null, ISecurityProvider securityProvider = null)
        {
            var environment = TradierBrokerageFactory.Configuration.Environment;
            var useSandbox = string.IsNullOrEmpty(environment) ? TradierBrokerageFactory.Configuration.UseSandbox : environment.ToLowerInvariant() == "paper";
            return new TradierBrokerage(null, orderProvider, securityProvider, null, useSandbox, TradierBrokerageFactory.Configuration.AccountId, TradierBrokerageFactory.Configuration.AccessToken);
        }

        // Swaps in a rest client that still calls Tradier and signals once a request for the resource has its response
        private static ManualResetEventSlim SignalFirstResponse(TradierBrokerage brokerage, string resource)
        {
            var signal = new ManualResetEventSlim(false);
            var realRestClient = GetPrivateField<IRestClient>(typeof(BaseWebsocketsBrokerage), brokerage, "_restClient");
            var restClient = new Mock<IRestClient>();
            restClient.Setup(x => x.Execute(It.IsAny<IRestRequest>()))
                .Returns((IRestRequest request) =>
                {
                    var response = realRestClient.Execute(request);
                    if (request.Resource == resource)
                    {
                        signal.Set();
                    }
                    return response;
                });
            SetPrivateField(typeof(BaseWebsocketsBrokerage), brokerage, "_restClient", restClient.Object);
            return signal;
        }

        private static T InvokeExecute<T>(TradierBrokerage brokerage, TradierApiRequestType type, int max, string resource = "user/profile", Method httpMethod = Method.GET) where T : new()
        {
            var method = typeof(TradierBrokerage)
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(x => x.Name == "Execute" && !x.GetParameters().Any(p => p.IsOut))
                .MakeGenericMethod(typeof(T));
            try
            {
                return (T)method.Invoke(brokerage, new object[] { new RestRequest(resource, httpMethod), type, "", max });
            }
            catch (TargetInvocationException e)
            {
                throw e.InnerException;
            }
        }

        private static void InvokeCheckForFills(TradierBrokerage brokerage)
        {
            InvokePrivate(brokerage, "CheckForFills");
        }

        private static object InvokePrivate(TradierBrokerage brokerage, string name, params object[] args)
        {
            var method = typeof(TradierBrokerage).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
            try
            {
                return method.Invoke(brokerage, args);
            }
            catch (TargetInvocationException e)
            {
                throw e.InnerException;
            }
        }

        private static void SetPrivateField(Type type, object instance, string name, object value)
        {
            type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(instance, value);
        }

        private static T GetPrivateField<T>(Type type, object instance, string name)
        {
            return (T)type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance);
        }

        private class GatedFeeModel : FeeModel
        {
            private readonly ManualResetEventSlim _entered;
            private readonly ManualResetEventSlim _release;
            private int _calls;

            public GatedFeeModel(ManualResetEventSlim entered, ManualResetEventSlim release)
            {
                _entered = entered;
                _release = release;
            }

            public override OrderFee GetOrderFee(OrderFeeParameters parameters)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    _entered.Set();
                    _release.Wait(TimeSpan.FromSeconds(10));
                }
                return OrderFee.Zero;
            }
        }

        private class TestableTradierBrokerage : TradierBrokerage
        {
            public static TradierOrderDirection ConvertDirectionPublic(OrderDirection direction, SecurityType securityType, decimal holdingQuantity)
            {
                return ConvertDirection(direction, securityType, holdingQuantity);
            }
        }
    }
}