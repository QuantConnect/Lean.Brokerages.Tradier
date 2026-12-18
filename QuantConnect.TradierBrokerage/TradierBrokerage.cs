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
 *
*/

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Api;
using QuantConnect.Data;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.Results;
using QuantConnect.Logging;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Util;
using RestSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using QuantConnect.Brokerages.CrossZero;
using System.Net.NetworkInformation;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QuantConnect.Brokerages.Tradier
{
    /// <summary>
    /// Tradier Class:
    ///  - Handle authentication.
    ///  - Data requests.
    ///  - Rate limiting.
    ///  - Placing orders.
    ///  - Getting user data.
    /// </summary>
    [BrokerageFactory(typeof(TradierBrokerageFactory))]
    public partial class TradierBrokerage : BaseWebsocketsBrokerage, IDataQueueHandler, IDataQueueUniverseProvider
    {
        // Pre/Post market sessions: https://documentation.tradier.com/brokerage-api/trading/getting-started
        // See section "Pre/Post Market Sessions"
        private static readonly MarketHoursSegment PreMarketSession = new MarketHoursSegment(
            MarketHoursState.PreMarket,
            new TimeSpan(4, 0, 0),
            new TimeSpan(9, 24, 0));
        private static readonly MarketHoursSegment PostMarketSession = new MarketHoursSegment(
            MarketHoursState.PostMarket,
            new TimeSpan(16, 0, 0),
            new TimeSpan(19, 55, 0));

        // an HTML body means the reverse proxy answered, not the Tradier API, e.g. an nginx '502 Bad Gateway' page
        private static readonly Regex HtmlResponseRegex = new (@"^\s*<(!doctype\s+html|html[\s>])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Tradier's error for canceling an order that is already filled or canceled
        private const string OrderAlreadyFinalizedError = "order already in finalized state:";

        private bool _useSandbox;
        private string _accountId;

        // we're reusing the equity exchange here to grab typical exchange hours
        private static readonly EquityExchange Exchange =
            new EquityExchange(MarketHoursDatabase.FromDataFolder().GetExchangeHours(Market.USA, null, SecurityType.Equity));

        private readonly SymbolPropertiesDatabase _symbolPropertiesDatabase = SymbolPropertiesDatabase.FromDataFolder();
        private TradierSymbolMapper _symbolMapper;

        // polling timer for checking for fill events
        private Timer _orderFillTimer;

        //Tradier Spec:
        private Dictionary<TradierApiRequestType, RateGate> _rateLimitNextRequest;

        private IAlgorithm _algorithm;
        private IOrderProvider _orderProvider;
        private ISecurityProvider _securityProvider;
        private IDataAggregator _aggregator;

        // we will send subscription requests in batches
        private Thread _subscribeThead;
        private readonly ManualResetEvent _subscribeProcedure = new(false);
        private readonly CancellationTokenSource _cancellationTokenSource = new();

        private readonly object _fillLock = new object();
        private readonly DateTime _initializationDateTime = DateTime.Now;
        private ConcurrentDictionary<long, TradierCachedOpenOrder> _cachedOpenOrdersByTradierOrderID;
        [ThreadStatic]
        private static OrderEvent _suppressedCrossZeroOrderEvent;

        // this is used to block reentrance when doing look ups for orders with IDs we don't have cached
        private readonly HashSet<long> _reentranceGuardByTradierOrderID = new HashSet<long>();

        private readonly FixedSizeHashQueue<long> _filledTradierOrderIDs = new FixedSizeHashQueue<long>(10000);

        // this is used to block reentrance when handling contingent orders
        private readonly HashSet<long> _contingentReentranceGuardByQCOrderID = new HashSet<long>();

        private readonly UnknownOrderIds _unknownTradierOrderIDs = new();
        // placements whose Tradier id isn't cached yet, the unknown order verification waits for them
        private int _pendingOrderPlacements;
        private readonly FixedSizeHashQueue<long> _verifiedUnknownTradierOrderIDs = new FixedSizeHashQueue<long>(1000);
        private readonly FixedSizeHashQueue<int> _cancelledQcOrderIDs = new FixedSizeHashQueue<int>(10000);
        private string _restApiUrl = "https://api.tradier.com/v1/";
        private string _restApiSandboxUrl = "https://sandbox.tradier.com/v1/";

        /// <summary>
        /// Returns the brokerage account's base currency
        /// </summary>
        public override string AccountBaseCurrency => Currencies.USD;

        /// <summary>
        /// Enables or disables concurrent processing of messages to and from the brokerage.
        /// </summary>
        public override bool ConcurrencyEnabled => true;

        /// <summary>
        /// Create a new Tradier Object:
        /// </summary>
        public TradierBrokerage() : base("Tradier Brokerage")
        {
        }

        /// <summary>
        /// Create a new Tradier Object:
        /// </summary>
        public TradierBrokerage(
            IAlgorithm algorithm,
            IOrderProvider orderProvider,
            ISecurityProvider securityProvider,
            IDataAggregator aggregator,
            bool useSandbox,
            string accountId,
            string accessToken)
            : base("Tradier Brokerage")
        {
            Initialize(
                wssUrl: WebSocketUrl,
                accountId: accountId,
                accessToken: accessToken,
                useSandbox: useSandbox,
                algorithm: algorithm,
                orderProvider: orderProvider,
                securityProvider: securityProvider,
                aggregator: aggregator
            );
        }

        #region Tradier client implementation

        /// <summary>
        /// Execute a authenticated call:
        /// </summary>
        private T Execute<T>(RestRequest request, TradierApiRequestType type, string rootName = "", int max = 10) where T : new()
        {
            return Execute<T>(request, type, out _, rootName, max);
        }

        /// <summary>
        /// Execute a authenticated call and hand back the raw body of the last response:
        /// </summary>
        /// <param name="purpose">What the request is made for, it decides how the request reports that Tradier is still unavailable after the retries</param>
        private T Execute<T>(RestRequest request, TradierApiRequestType type, out string rawContent, string rootName = "", int max = 10,
            RequestPurpose purpose = RequestPurpose.Default) where T : new()
        {
            var method = "TradierBrokerage.Execute." + request.Resource;
            var parameters = request.Parameters.Select(x => x.Name + ": " + x.Value);

            // a failed order placement may still have reached Tradier, retrying it could place the order twice
            var isOrderPlacement = request.Method == Method.POST && type == TradierApiRequestType.Orders;
            max = isOrderPlacement ? 0 : max;

            for (var attempt = 0; ; attempt++)
            {
                if (attempt != 0)
                {
                    Thread.Sleep(3000);
                    Log.Trace(method + "(): Begin attempt " + attempt);
                }

                //Wait for the API rate limiting
                _rateLimitNextRequest[type].WaitToProceed();

                //Send the request:
                var raw = RestClient.Execute(request);
                rawContent = raw.Content;

                if (!raw.IsSuccessful)
                {
                    Log.Error($"TradierBrokerage.Execute(1): {request.Method} {RestClient.BuildUri(request)} failed. " +
                        $"Status: {raw.StatusCode} ({raw.ResponseStatus}). " +
                        $"Parameters: {string.Join(", ", parameters)}. " +
                        $"Error: {raw.ErrorMessage}. " +
                        $"Response: {raw.Content}");

                    var isAccessDenied = raw.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

                    // fault errors, e.g. {"fault":{"faultstring":"Datastore Error","detail":{...}}}
                    if (raw.Content.Contains("\"fault\""))
                    {
                        var fault = JsonConvert.DeserializeObject<TradierFaultContainer>(raw.Content);
                        var description = fault?.Fault?.Description ?? raw.Content;

                        // fail fast only on non-retryable authentication faults (e.g. "Invalid Access Token");
                        // transient backend faults (e.g. "Datastore Error") fall through to the retry logic below
                        if (isAccessDenied || description.Contains("Access Token", StringComparison.OrdinalIgnoreCase))
                        {
                            OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Error, "TradierFault", description));

                            return default(T);
                        }
                    }

                    // this happens when we try to cancel a filled or cancelled order
                    if (raw.Content.Contains(OrderAlreadyFinalizedError))
                    {
                        if (request.Method == Method.DELETE)
                        {
                            var orderId = raw.ResponseUri.Segments.LastOrDefault() ?? "[unknown]";

                            OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "OrderAlreadyFilledOrCancelled",
                                "Unable to cancel the order because it has already been filled or cancelled. TradierOrderId: " + orderId
                            ));
                        }
                        return default(T);
                    }

                    // this happens when we placing a pre/post market limit order outsite the actual pre/post market segments.
                    // e.g.: Invalid parameter, duration: pre market no longer available
                    if (raw.Content.Contains("Invalid parameter, duration:"))
                    {
                        OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "NotExtendedMarketSegment",
                            $"Unable to place Pre/Post market hours order outside a Pre/Post market segment: {raw.Content}"
                        ));
                        return default(T);
                    }

                    // this happens when a request for historical data should return an empty response
                    if (type == TradierApiRequestType.Data && rootName == "series")
                    {
                        return new T();
                    }

                    if (attempt < max && !isAccessDenied)
                    {
                        Log.Trace(method + "(2): Attempting again...");
                        continue;
                    }

                    // TradierPlaceOrder invalidates the order and reports the failure, it doesn't have to stop the algorithm
                    if (isOrderPlacement)
                    {
                        return default(T);
                    }

                    // this body becomes the user's runtime error message: a proxy's HTML page is noise, log it only
                    var detail = HtmlResponseRegex.IsMatch(raw.Content ?? string.Empty)
                        ? "Tradier's API is likely temporarily unavailable, please contact support if it persists."
                        : $"Response: {raw.Content}";

                    var tradierUnavailable = raw.StatusCode == 0 || (int)raw.StatusCode >= 500;
                    var messageType = tradierUnavailable ? GetOutageMessageType(purpose) : BrokerageMessageType.Error;

                    var retries = isAccessDenied ? string.Empty : $" and the request still failed after {max} retries";

                    OnMessage(new BrokerageMessageEvent(messageType, raw.StatusCode.ToStringInvariant(),
                        $"Tradier returned {raw.StatusCode} for {request.Method} {request.Resource}{retries}. {detail}"));

                    return default(T);
                }

                var response = default(T);
                try
                {
                    if (!string.IsNullOrEmpty(rootName))
                    {
                        if (TryDeserializeRemoveRoot(raw.Content, rootName, out response))
                        {
                            // if we are able to successfully deserialize the rootName, even if null, return it. For example if there is no historical data
                            // tradier will just return success response with null value in 'rootName' and we don't want to retry & sleep because of it
                            return response;
                        }
                    }
                    else
                    {
                        response = JsonConvert.DeserializeObject<T>(raw.Content);
                    }
                }
                catch (Exception e)
                {
                    // a transiently malformed body (e.g. an HTML maintenance/error page served instead of JSON) can fail
                    // deserialization; treat it like the other transient failures and retry before raising a fatal error
                    Log.Error($"{method}(JsonError): Parameters: {string.Join(",", parameters)} Response: {raw.Content} Error: {e.Message}");
                    if (attempt < max)
                    {
                        Log.Trace(method + "(JsonError): Attempting again...");
                        continue;
                    }
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Error, "JsonError", $"Error deserializing message: {raw.Content} Error: {e.Message}"));
                }

                if (raw.ErrorException != null)
                {
                    if (attempt < max)
                    {
                        Log.Trace(method + "(3): Attempting again...");
                        continue;
                    }

                    Log.Trace(method + "(3): Parameters: " + string.Join(",", parameters));
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, raw.ErrorException.GetType().Name, raw.ErrorException.ToString()));

                    const string message = "Error retrieving response.  Check inner details for more info.";
                    throw new ApplicationException(message, raw.ErrorException);
                }

                if (response == null)
                {
                    if (attempt < max)
                    {
                        Log.Trace(method + "(4): Attempting again...");
                        continue;
                    }

                    Log.Trace(method + "(4): Parameters: " + string.Join(",", parameters));
                    Log.Error(method + "(4): NULL Response: Raw Response: " + raw.Content);
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "NullResponse", raw.Content));
                }

                return response;
            }
        }

        /// <summary>
        /// Gets the type of the message a request uses to report that Tradier is unavailable (a 5xx or no response) after its retries.
        /// Only the fill polling of a brokerage that tracks orders reports a disconnection, which lets Lean wait out a Tradier outage
        /// </summary>
        private BrokerageMessageType GetOutageMessageType(RequestPurpose purpose)
        {
            switch (purpose)
            {
                case RequestPurpose.FillPolling:
                    return _orderProvider == null ? BrokerageMessageType.Error : BrokerageMessageType.Disconnect;

                case RequestPurpose.OrderIdLookup:
                    return BrokerageMessageType.Warning;

                default:
                    return BrokerageMessageType.Error;
            }
        }

        /// <summary>
        /// Using this auth token get the tradier user:
        /// </summary>
        /// <remarks>
        /// Returns null if the request was unsucessful
        /// </remarks>
        /// <returns>Tradier user model:</returns>
        public TradierUser GetUserProfile()
        {
            var request = new RestRequest("user/profile", Method.GET);
            var userContainer = Execute<TradierUserContainer>(request, TradierApiRequestType.Standard);
            return userContainer.Profile;
        }

        /// <summary>
        /// Get all the users balance information:
        /// </summary>
        /// <remarks>
        /// Returns null if the request was unsucessful
        /// </remarks>
        /// <returns>Balance</returns>
        public TradierBalanceDetails GetBalanceDetails()
        {
            var request = new RestRequest($"accounts/{_accountId}/balances", Method.GET);
            var balContainer = Execute<TradierBalance>(request, TradierApiRequestType.Standard);

            return balContainer?.Balances;
        }

        /// <summary>
        /// Get a list of the tradier positions for this account:
        /// </summary>
        /// <remarks>
        /// Returns null if the request was unsucessful
        /// </remarks>
        /// <returns>Array of the symbols we hold.</returns>
        public List<TradierPosition> GetPositions()
        {
            var request = new RestRequest($"accounts/{_accountId}/positions", Method.GET);
            var positionContainer = Execute<TradierPositionsContainer>(request, TradierApiRequestType.Standard);

            if (positionContainer?.TradierPositions?.Positions == null)
            {
                // we had a successful call but there weren't any positions
                Log.Trace("Tradier.Positions(): No positions found");
                return new List<TradierPosition>();
            }

            return positionContainer.TradierPositions.Positions;
        }

        /// <summary>
        /// Get a list of historical events for this account:
        /// </summary>
        /// <remarks>
        /// Returns null if the request was unsucessful
        /// </remarks>
        public List<TradierEvent> GetAccountEvents()
        {
            var request = new RestRequest($"accounts/{_accountId}/history", Method.GET);

            var eventContainer = Execute<TradierEventContainer>(request, TradierApiRequestType.Standard);

            if (eventContainer.TradierEvents?.Events == null)
            {
                // we had a successful call but there weren't any events
                Log.Trace("Tradier.GetAccountEvents(): No events found");
                return new List<TradierEvent>();
            }

            return eventContainer.TradierEvents.Events;
        }

        /// <summary>
        /// GainLoss of recent trades for this account:
        /// </summary>
        public List<TradierGainLoss> GetGainLoss()
        {
            var request = new RestRequest($"accounts/{_accountId}/gainloss");

            var gainLossContainer = Execute<TradierGainLossContainer>(request, TradierApiRequestType.Standard);

            if (gainLossContainer.GainLossClosed?.ClosedPositions == null)
            {
                // we had a successful call but there weren't any records returned
                Log.Trace("Tradier.GetGainLoss(): No gain loss found");
                return new List<TradierGainLoss>();
            }

            return gainLossContainer.GainLossClosed.ClosedPositions;
        }

        /// <summary>
        /// Get Intraday and pending orders for users account: accounts/{account_id}/orders
        /// </summary>
        /// <param name="orders">The orders, empty if there are none or the request failed</param>
        /// <param name="purpose">What the orders are read for</param>
        /// <returns>False if the request failed, the failure was already reported</returns>
        private bool TryGetIntradayAndPendingOrders(out List<TradierOrder> orders, RequestPurpose purpose = RequestPurpose.Default)
        {
            var request = new RestRequest($"accounts/{_accountId}/orders");
            var ordersContainer = Execute<TradierOrdersContainer>(request, TradierApiRequestType.Standard, out _, purpose: purpose);

            orders = [];
            if (ordersContainer == null)
            {
                return false;
            }

            if (ordersContainer.Orders == null)
            {
                // we had a successful call but there weren't any orders returned
                Log.Trace("Tradier.FetchOrders(): No orders found");
                return true;
            }

            orders = ordersContainer.Orders.Orders;
            return true;
        }

        /// <summary>
        /// Get information about a specific order: accounts/{account_id}/orders/{id}
        /// </summary>
        public TradierOrderDetailed GetOrder(long orderId)
        {
            var request = new RestRequest($"accounts/{_accountId}/orders/" + orderId);
            var detailsParent = Execute<TradierOrderDetailedContainer>(request, TradierApiRequestType.Standard);
            if (detailsParent?.DetailedOrder == null)
            {
                Log.Error("Tradier.GetOrder(): Null response.");
                return new TradierOrderDetailed();
            }

            return detailsParent.DetailedOrder;
        }

        /// <summary>
        /// Place Order through API.
        /// accounts/{account-id}/orders
        /// </summary>
        private TradierOrderResponse PlaceOrder(
            TradierOrderClass classification,
            TradierOrderDirection direction,
            string symbol,
            decimal quantity,
            decimal price,
            decimal stop,
            string optionSymbol,
            TradierOrderType type,
            TradierOrderDuration duration,
            out string rawContent)
        {
            //Compose the request:
            var request = new RestRequest($"accounts/{_accountId}/orders");

            //Add data:
            request.AddParameter("class", GetEnumDescription(classification));
            request.AddParameter("symbol", symbol);
            request.AddParameter("duration", GetEnumDescription(duration));
            request.AddParameter("type", GetEnumDescription(type));
            request.AddParameter("quantity", quantity);
            request.AddParameter("side", GetEnumDescription(direction));

            //Add optionals:
            if (price > 0) request.AddParameter("price", Math.Round(price, 2));
            if (stop > 0) request.AddParameter("stop", Math.Round(stop, 2));
            if (!string.IsNullOrWhiteSpace(optionSymbol)) request.AddParameter("option_symbol", optionSymbol);

            //Set Method:
            request.Method = Method.POST;

            return Execute<TradierOrderResponse>(request, TradierApiRequestType.Orders, out rawContent);
        }

        /// <summary>
        /// Update an exiting Tradier Order:
        /// </summary>
        public TradierOrderResponse ChangeOrder(
            long orderId,
            TradierOrderType type = TradierOrderType.Market,
            TradierOrderDuration duration = TradierOrderDuration.GTC,
            decimal price = 0,
            decimal stop = 0)
        {
            //Create Request:
            var request = new RestRequest($"accounts/{_accountId}/orders/{orderId}")
            {
                Method = Method.PUT
            };

            //Add Data:
            request.AddParameter("type", GetEnumDescription(type));
            request.AddParameter("duration", GetEnumDescription(duration));
            if (price != 0) request.AddParameter("price", Math.Round(price, 2).ToString(CultureInfo.InvariantCulture));
            if (stop != 0) request.AddParameter("stop", Math.Round(stop, 2).ToString(CultureInfo.InvariantCulture));

            //Send:
            return Execute<TradierOrderResponse>(request, TradierApiRequestType.Orders);
        }

        /// <summary>
        /// Cancel the order with this account and id number
        /// </summary>
        public TradierOrderResponse CancelOrder(long orderId)
        {
            return CancelOrder(orderId, out _);
        }

        /// <summary>
        /// Cancel the order with this account and id number and hand back the raw body of the last response
        /// </summary>
        private TradierOrderResponse CancelOrder(long orderId, out string rawContent)
        {
            //Compose Request:
            var request = new RestRequest($"accounts/{_accountId}/orders/{orderId}")
            {
                Method = Method.DELETE
            };

            //Transmit Request:
            return Execute<TradierOrderResponse>(request, TradierApiRequestType.Orders, out rawContent);
        }

        /// <summary>
        /// List of quotes for symbols
        /// </summary>
        public List<TradierQuote> GetQuotes(List<string> symbols)
        {
            if (symbols.Count == 0)
            {
                return new List<TradierQuote>();
            }

            //Send Request:
            var request = new RestRequest("markets/quotes", Method.GET);
            var csvSymbols = string.Join(",", symbols);
            request.AddParameter("symbols", csvSymbols, ParameterType.QueryString);

            var dataContainer = Execute<TradierQuoteContainer>(request, TradierApiRequestType.Data, "quotes");
            // can return null quotes and not really be failing for cases where the provided symbols do not match
            return dataContainer?.Quotes ?? new List<TradierQuote>();
        }

        /// <summary>
        /// Gets the underlying asset for the specified brokerage option symbol.
        /// </summary>
        /// <param name="brokerageSymbol">The brokerage option symbol</param>
        /// <returns>The underlying asset symbol, or null if not found</returns>
        private string GetUnderlyingAssetByBrokerageSymbol(string brokerageSymbol)
        {
            var quotes = GetQuotes(new List<string> { brokerageSymbol });
            var quote = quotes?.FirstOrDefault();
            return quote?.Options_UnderlyingAsset;
        }

        /// <summary>
        /// Get the historical bars for this period
        /// </summary>
        private IEnumerable<TradierTimeSeries> GetTimeSeries(HistoryRequest historyRequest, DateTime startUtc, DateTime endUtc, TradierTimeSeriesIntervals interval)
        {
            // Create and send request, take into account tradier limitations, else we get an error like:
            // 'Invalid parameter, start: must be on or after 2024-01-15 00:00:00.'
            // ref https://documentation.tradier.com/brokerage-api/markets/get-timesales
            /*
Interval	Data Available (Open)	Data Available (All)
    tick	5 days					N/A
    1min	20 days					10 days
    5min	40 days					18 days
    15min	40 days					18 days
             */
            TimeSpan maximumTimeAgo;
            if (interval == TradierTimeSeriesIntervals.FifteenMinutes || interval == TradierTimeSeriesIntervals.FiveMinutes)
            {
                maximumTimeAgo = TimeSpan.FromDays(40);
            }
            else if (interval == TradierTimeSeriesIntervals.OneMinute)
            {
                maximumTimeAgo = TimeSpan.FromDays(20);
            }
            else if (interval == TradierTimeSeriesIntervals.Tick)
            {
                maximumTimeAgo = TimeSpan.FromDays(5);
            }
            else
            {
                throw new ArgumentException($"Invalid TradierTimeSeriesIntervals value: {interval}");
            }

            var earliestStartUtc = DateTime.UtcNow.ConvertFromUtc(TimeZones.NewYork).Add(-maximumTimeAgo).ConvertToUtc(TimeZones.NewYork);
            if (startUtc < earliestStartUtc)
            {
                if (!_loggedInvalidStartTimeForHistory)
                {
                    _loggedInvalidStartTimeForHistory = true;
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "InvalidStartTime", "Warning: Adjusting history request start time to fit Tradier limitations"));
                }

                startUtc = earliestStartUtc;
                if (startUtc > endUtc)
                {
                    yield break;
                }
            }

            var requestEnd = endUtc;
            var requestStart = startUtc;

            // we ask tick data in chunks, if not tradier API blows up
            if (interval == TradierTimeSeriesIntervals.Tick && requestEnd > (requestStart + Time.OneHour))
            {
                requestEnd = requestStart + Time.OneHour;
            }

            var ticker = _symbolMapper.GetBrokerageSymbol(historyRequest.Symbol);
            var exchangeTz = historyRequest.ExchangeHours.TimeZone;
            do
            {
                var requestStartLocal = requestStart.ConvertFromUtc(exchangeTz);
                var requestEndLocal = requestEnd.ConvertFromUtc(exchangeTz);
                if (historyRequest.ExchangeHours.IsOpen(requestStartLocal, requestEndLocal, historyRequest.IncludeExtendedMarketHours))
                {
                    var request = new RestRequest("markets/timesales", Method.GET);
                    request.AddParameter("symbol", ticker, ParameterType.QueryString);
                    request.AddParameter("interval", GetEnumDescription(interval), ParameterType.QueryString);
                    request.AddParameter("start", requestStart.ConvertFromUtc(TimeZones.NewYork).ToStringInvariant("yyyy-MM-dd HH:mm"), ParameterType.QueryString);
                    request.AddParameter("end", requestEnd.ConvertFromUtc(TimeZones.NewYork).ToStringInvariant("yyyy-MM-dd HH:mm"), ParameterType.QueryString);
                    request.AddParameter("session_filter", historyRequest.IncludeExtendedMarketHours ? "all" : "open", ParameterType.QueryString);
                    var dataContainer = Execute<TradierTimeSeriesContainer>(request, TradierApiRequestType.Data, "series");

                    // there could be no data the requested symbol and time, tradier will return null
                    foreach (var point in dataContainer?.TimeSeries ?? Enumerable.Empty<TradierTimeSeries>())
                    {
                        yield return point;
                    }
                }

                requestStart += Time.OneHour;
                requestEnd += Time.OneHour;
            }
            while (requestEnd < endUtc);
        }

        /// <summary>
        /// Get full daily, weekly or monthly bars of historical periods:
        /// </summary>
        private List<TradierHistoryBar> GetHistoricalData(Symbol symbol,
            DateTime startUtc,
            DateTime endUtc,
            TradierHistoricalDataIntervals interval = TradierHistoricalDataIntervals.Daily)
        {
            // Create and send request
            var ticker = _symbolMapper.GetBrokerageSymbol(symbol);
            var request = new RestRequest("markets/history", Method.GET);
            request.AddParameter("symbol", ticker, ParameterType.QueryString);
            request.AddParameter("start", startUtc.ConvertFromUtc(TimeZones.NewYork).ToStringInvariant("yyyy-MM-dd"), ParameterType.QueryString);
            request.AddParameter("end", endUtc.ConvertFromUtc(TimeZones.NewYork).ToStringInvariant("yyyy-MM-dd"), ParameterType.QueryString);
            request.AddParameter("interval", GetEnumDescription(interval));
            var dataContainer = Execute<TradierHistoryDataContainer>(request, TradierApiRequestType.Data, "history");

            // there could be no data the requested symbol and time, tradier will return null
            return dataContainer?.Data ?? new List<TradierHistoryBar>();
        }

        /// <summary>
        /// Get the current market status
        /// </summary>
        public TradierMarketStatus GetMarketStatus()
        {
            var request = new RestRequest("markets/clock", Method.GET);
            return Execute<TradierMarketStatus>(request, TradierApiRequestType.Data, "clock");
        }

        /// <summary>
        /// Get the list of days status for this calendar month, year:
        /// </summary>
        public List<TradierCalendarDay> GetMarketCalendar(int month, int year)
        {
            var request = new RestRequest("markets/calendar", Method.GET);
            request.AddParameter("month", month.ToStringInvariant());
            request.AddParameter("year", year.ToStringInvariant());
            var calendarContainer = Execute<TradierCalendarStatus>(request, TradierApiRequestType.Data, "calendar");
            return calendarContainer.Days.Days;
        }

        /// <summary>
        /// Get the list of days status for this calendar month, year:
        /// </summary>
        public List<TradierSearchResult> Search(string query, bool includeIndexes = true)
        {
            var request = new RestRequest("markets/search", Method.GET);
            request.AddParameter("q", query);
            request.AddParameter("indexes", includeIndexes.ToStringInvariant());
            var searchContainer = Execute<TradierSearchContainer>(request, TradierApiRequestType.Data, "securities");
            return searchContainer.Results;
        }

        /// <summary>
        /// Get the list of days status for this calendar month, year:
        /// </summary>
        public List<TradierSearchResult> LookUpSymbol(string query, bool includeIndexes = true)
        {
            var request = new RestRequest("markets/lookup", Method.GET);
            request.AddParameter("q", query);
            request.AddParameter("indexes", includeIndexes.ToStringInvariant());
            var searchContainer = Execute<TradierSearchContainer>(request, TradierApiRequestType.Data, "securities");
            return searchContainer.Results;
        }

        /// <summary>
        /// Get the options symbols of one option root of the given underlying.
        /// </summary>
        /// <param name="underlying">Underlying symbol of the chain</param>
        /// <param name="root">Option root of the chain, an underlying can have several (SPX: SPX and SPXW)</param>
        /// <returns>Options lookup results</returns>
        private TradierOptionsLookupResult GetOptionsLookup(string underlying, string root)
        {
            var request = new RestRequest("markets/options/lookup", Method.GET);
            request.AddParameter("underlying", underlying, ParameterType.QueryString);
            var optionsContainer = Execute<List<TradierOptionsLookupResult>>(request, TradierApiRequestType.Data, "symbols");
            if (optionsContainer != null)
            {
                foreach (var optionsLookup in optionsContainer)
                {
                    if (string.Equals(optionsLookup.RootSymbol, root))
                    {
                        return optionsLookup;
                    }
                }
            }

            return new TradierOptionsLookupResult();
        }

        /// <summary>
        /// Convert the C# Enums back to the Tradier API Equivalent:
        /// </summary>
        private string GetEnumDescription(Enum value)
        {
            // Get the Description attribute value for the enum value
            var fi = value.GetType().GetField(value.ToString());
            var attributes = (EnumMemberAttribute[])fi.GetCustomAttributes(typeof(EnumMemberAttribute), false);

            if (attributes.Length > 0)
            {
                return attributes[0].Value;
            }
            else
            {
                return value.ToString();
            }
        }

        /// <summary>
        /// Get the rype inside the nested root:
        /// </summary>
        private bool TryDeserializeRemoveRoot<T>(string json, string rootName, out T obj)
        {
            obj = default;
            var success = false;

            try
            {
                //Dynamic deserialization:
                dynamic dynDeserialized = JsonConvert.DeserializeObject(json);
                obj = JsonConvert.DeserializeObject<T>(dynDeserialized[rootName].ToString());

                // if we arrieved here without exploding it's a success even if obj is null, because that's what we got back
                success = true;
            }
            catch (Exception err)
            {
                Log.Error(err, "RootName: " + rootName);
            }

            return success;
        }

        #endregion Tradier client implementation

        #region IBrokerage implementation

        /// <summary>
        /// Returns true if we're currently connected to the broker
        /// </summary>
        public override bool IsConnected => WebSocket.IsOpen;

        /// <summary>
        /// Gets all open orders on the account.
        /// NOTE: The order objects returned do not have QC order IDs.
        /// </summary>
        /// <returns>The open orders returned from IB</returns>
        public override List<Order> GetOpenOrders()
        {
            var orders = new List<Order>();
            if (!TryGetIntradayAndPendingOrders(out var openOrders))
            {
                return orders;
            }

            List<long> unsupportedOrderIDs = [];
            foreach (var openOrder in openOrders.Where(OrderIsOpen))
            {
                // skipped orders stay out of the cache too, else the fill polling would look for a Lean order that doesn't exist
                if (!TryConvertOrder(openOrder, out var leanOrder))
                {
                    unsupportedOrderIDs.Add(openOrder.Id);
                    continue;
                }

                // make sure our internal collection is up to date as well
                UpdateCachedOpenOrder(openOrder.Id, openOrder);
                orders.Add(leanOrder);
            }

            if (unsupportedOrderIDs.Count > 0)
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "UnprocessableOrderId",
                    $"Tradier open order id(s) {string.Join(", ", unsupportedOrderIDs)} are not supported, so they will not be tracked."));
            }

            return orders;
        }

        /// <summary>
        /// Gets all holdings for the account
        /// </summary>
        /// <returns>The current holdings from the account</returns>
        public override List<Holding> GetAccountHoldings()
        {
            var holdings = GetPositions().Select(ConvertHolding).Where(x => x.Quantity != 0).ToList();
            var tickers = holdings.Select(x => _symbolMapper.GetBrokerageSymbol(x.Symbol)).ToList();

            var quotes = GetQuotes(tickers).ToDictionary(x => x.Symbol);
            foreach (var holding in holdings)
            {
                var ticker = _symbolMapper.GetBrokerageSymbol(holding.Symbol);

                TradierQuote quote;
                if (quotes.TryGetValue(ticker, out quote))
                {
                    holding.MarketPrice = quote.Last;
                }
            }
            return holdings;
        }

        /// <summary>
        /// Gets the current cash balance for each currency held in the brokerage account
        /// </summary>
        /// <returns>The current cash balance for each currency available for trading</returns>
        public override List<CashAmount> GetCashBalance()
        {
            var balanceDetails = GetBalanceDetails();
            if (balanceDetails == null)
            {
                return new List<CashAmount>();
            }

            return new List<CashAmount>
            {
                new CashAmount(balanceDetails.TotalCash, Currencies.USD)
            };
        }

        /// <summary>
        /// Places a new order and assigns a new broker ID to the order
        /// </summary>
        /// <param name="order">The order to be placed</param>
        /// <returns>True if the request for a new order has been placed, false otherwise</returns>
        public override bool PlaceOrder(Order order)
        {
            Log.Trace("TradierBrokerage.PlaceOrder(): " + order);

            if (_cancelledQcOrderIDs.Contains(order.Id))
            {
                Log.Trace("TradierBrokerage.PlaceOrder(): Cancelled Order: " + order.Id + " - " + order);
                return false;
            }

            // before doing anything, verify only one outstanding order per symbol
            var orderClass = ConvertSecurityType(order.SecurityType);
            var ticker = _symbolMapper.GetBrokerageSymbol(order.Symbol);
            var cachedOpenOrder = _cachedOpenOrdersByTradierOrderID.Values.FirstOrDefault(x => x.IsActiveFor(orderClass, ticker));
            if (cachedOpenOrder != null)
            {
                var qcOrder = _orderProvider.GetOrdersByBrokerageId(cachedOpenOrder.Order.Id)?.SingleOrDefault();
                if (qcOrder == null)
                {
                    // clean up our mess, this should never be encountered.
                    TradierCachedOpenOrder tradierOrder;
                    Log.Error("TradierBrokerage.PlaceOrder(): Unable to locate existing QC Order when verifying single outstanding order per symbol.");
                    _cachedOpenOrdersByTradierOrderID.TryRemove(cachedOpenOrder.Order.Id, out tradierOrder);
                }
                // if the qc order is still listed as open, then we have an issue, attempt to cancel it before placing this new order
                else if (qcOrder.Status.IsOpen())
                {
                    // let the world know what we're doing
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "OneOrderPerSymbol",
                        "Tradier Brokerage currently only supports one outstanding order per symbol. Canceled old order: " + qcOrder.Id)
                        );

                    // don't worry about the response here, if it couldn't be canceled it was
                    // more than likely already filled, either way we'll trust we're clean to proceed
                    // with this new order
                    CancelOrder(qcOrder);
                }
            }

            var holdingQuantity = _securityProvider.GetHoldingsQuantity(order.Symbol);

            var isPlaceCrossOrder = TryCrossZeroPositionOrder(order, holdingQuantity);

            if (isPlaceCrossOrder == null)
            {
                var orderRequest = new TradierPlaceOrderRequest(order, order.Quantity, ConvertSecurityType(order.SecurityType), holdingQuantity, order.Type, _symbolMapper, _securityProvider);
                var response = TradierPlaceOrder(orderRequest);
                if (response == null || !response.Errors.Errors.IsNullOrEmpty())
                {
                    return false;
                }
                return true;
            }
            return isPlaceCrossOrder.Value;
        }

        /// <summary>
        /// Places an order that crosses zero (transitions from a short position to a long position or vice versa) and returns the response.
        /// This method implements brokerage-specific logic for placing such orders using Tradier brokerage.
        /// </summary>
        /// <param name="crossZeroOrderRequest">The request object containing details of the cross zero order to be placed.</param>
        /// <param name="isPlaceOrderWithLeanEvent">
        /// A boolean indicating whether the order should be placed with triggering a Lean event.
        /// Default is <c>true</c>, meaning Lean events will be triggered.
        /// </param>
        /// <returns>
        /// A <see cref="CrossZeroOrderResponse"/> object indicating the result of the order placement.
        /// </returns>
        protected override CrossZeroOrderResponse PlaceCrossZeroOrder(CrossZeroFirstOrderRequest crossZeroOrderRequest, bool isPlaceOrderWithLeanEvent)
        {
            var orderRequest = new TradierPlaceOrderRequest(crossZeroOrderRequest.LeanOrder, crossZeroOrderRequest.OrderQuantity, ConvertSecurityType(crossZeroOrderRequest.LeanOrder.SecurityType), crossZeroOrderRequest.OrderQuantityHolding, crossZeroOrderRequest.OrderType, _symbolMapper, _securityProvider);
            var response = TradierPlaceOrder(orderRequest, isPlaceOrderWithLeanEvent);
            if (response == null || !response.Errors.Errors.IsNullOrEmpty())
            {
                return new CrossZeroOrderResponse(string.Empty, false);
            }
            return new CrossZeroOrderResponse(response.Order.Id.ToStringInvariant(), true);
        }

        /// <summary>
        /// Updates the order with the same id
        /// </summary>
        /// <param name="order">The new order information</param>
        /// <returns>True if the request was made for the order to be updated, false otherwise</returns>
        public override bool UpdateOrder(Order order)
        {
            Log.Trace("TradierBrokerage.UpdateOrder(): " + order);

            if (!order.BrokerId.Any())
            {
                // we need the brokerage order id in order to perform an update
                Log.Trace("TradierBrokerage.UpdateOrder(): Unable to update order without BrokerId.");
                return false;
            }

            if (!TryGetUpdateCrossZeroOrderQuantity(order, out _))
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, "TradierBrokerage.UpdateOrder(): Unable to modify order quantities."));
                return false;
            }

            // there's only one active tradier order per qc order, find it
            var activeOrder = order.BrokerId
                .Select(brokerId => _cachedOpenOrdersByTradierOrderID.TryGetValue(Parse.Long(brokerId), out var cached) ? cached : null)
                .SingleOrDefault(cached => cached != null && !cached.CancelPending);

            if (activeOrder == null)
            {
                Log.Trace("Unable to locate active Tradier order for QC order id: " + order.Id + " with Tradier ids: " + string.Join(", ", order.BrokerId));
                return false;
            }

            var orderType = ConvertOrderType(order.Type);
            var orderDuration = GetOrderDuration(order, _securityProvider);
            var limitPrice = GetLimitPrice(order);
            var stopPrice = GetStopPrice(order);
            var response = ChangeOrder(activeOrder.Order.Id,
                orderType,
                orderDuration,
                limitPrice,
                stopPrice
                );

            if (!response.Errors.Errors.IsNullOrEmpty())
            {
                string errors = string.Join(", ", response.Errors.Errors);
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "UpdateFailed", "Failed to update Tradier order id: " + activeOrder.Order.Id + ". " + errors));
                return false;
            }

            // success
            OnOrderEvent(new OrderEvent(order, DateTime.UtcNow, OrderFee.Zero)
            { Status = OrderStatus.UpdateSubmitted });

            return true;
        }

        /// <summary>
        /// Cancels the order with the specified ID
        /// </summary>
        /// <param name="order">The order to cancel</param>
        /// <returns>True if the request was made for the order to be canceled, false otherwise</returns>
        public override bool CancelOrder(Order order)
        {
            Log.Trace("TradierBrokerage.CancelOrder(): " + order);

            if (!order.BrokerId.Any())
            {
                Log.Trace("TradierBrokerage.CancelOrder(): Unable to cancel order without BrokerId.");
                return false;
            }

            // add this id to the cancelled list, this is to prevent resubmits of certain simulated order
            // types, such as market on close
            _cancelledQcOrderIDs.Add(order.Id);

            var cancelRequested = false;
            foreach (var orderID in order.BrokerId.ToList())
            {
                var id = Parse.Long(orderID);
                var registeredCancel = _cachedOpenOrdersByTradierOrderID.TryGetValue(id, out var tradierOrder)
                    && tradierOrder.TryBeginCancel();

                TradierOrderResponse response;
                string rawContent;
                var cancelAccepted = false;
                try
                {
                    response = CancelOrder(id, out rawContent);
                    cancelAccepted = response != null && response.Errors.Errors.IsNullOrEmpty() && response.Order?.Status == "ok";
                }
                finally
                {
                    if (registeredCancel || (cancelAccepted && _cachedOpenOrdersByTradierOrderID.TryGetValue(id, out tradierOrder)))
                    {
                        tradierOrder.CompleteCancel(registeredCancel, cancelAccepted, out var pendingCrossZeroOrder, out var cancelOpeningLeg);
                        if (pendingCrossZeroOrder != null)
                        {
                            ResolvePendingCrossZeroClosingLeg(id, pendingCrossZeroOrder, cancelOpeningLeg);
                        }
                    }
                }

                if (response == null)
                {
                    // the filled closing part of an order crossing zero mustn't keep its opening part from being canceled
                    if (rawContent != null && rawContent.Contains(OrderAlreadyFinalizedError))
                    {
                        continue;
                    }
                    return false;
                }
                cancelRequested = true;
            }

            return cancelRequested;
        }

        /// <summary>
        /// Disconnects the client from the broker's remote servers
        /// </summary>
        public override void Disconnect()
        {
            if (WebSocket != null && WebSocket.IsOpen)
            {
                WebSocket.Close();
            }

            _orderFillTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>
        /// Dispose of the brokerage instance
        /// </summary>
        public override void Dispose()
        {
            _subscribeThead.StopSafely(TimeSpan.FromSeconds(5), _cancellationTokenSource);
            _orderFillTimer.DisposeSafely();
        }

        /// <summary>
        /// Event invocator for the Message event
        /// </summary>
        /// <param name="e">The error</param>
        protected override void OnMessage(BrokerageMessageEvent e)
        {
            var message = e;
            if (Exchange.DateTimeIsOpen(DateTime.Now) && ErrorsDuringMarketHours.Contains(e.Code))
            {
                // elevate this to an error
                message = new BrokerageMessageEvent(BrokerageMessageType.Error, e.Code, e.Message);
            }
            base.OnMessage(message);
        }

        /// <summary>
        /// Event invocator for the OrderFilled event
        /// </summary>
        /// <param name="e">The order event</param>
        protected override void OnOrderEvent(OrderEvent e)
        {
            if (ReferenceEquals(e, _suppressedCrossZeroOrderEvent))
            {
                return;
            }

            base.OnOrderEvent(e);
        }

        /// <summary>
        /// Places an order using the Tradier brokerage and returns the response.
        /// </summary>
        /// <param name="order">The request object containing details of the order to be placed.</param>
        /// <param name="isSubmittedEvent">
        /// A boolean indicating whether a submitted event should be triggered.
        /// Default is <c>true</c>, meaning the submitted event will be triggered.
        /// </param>
        /// <returns>
        /// A <see cref="TradierOrderResponse"/> object indicating the result of the order placement.
        /// </returns>
        private TradierOrderResponse TradierPlaceOrder(TradierPlaceOrderRequest order, bool isSubmittedEvent = true)
        {
            // until the response is back and the id cached, the fill polling can't tell this order from one placed outside
            Interlocked.Increment(ref _pendingOrderPlacements);
            try
            {
                return TradierPlaceOrderAndCache(order, isSubmittedEvent);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingOrderPlacements);
            }
        }

        private TradierOrderResponse TradierPlaceOrderAndCache(TradierPlaceOrderRequest order, bool isSubmittedEvent)
        {
            string stopLimit = string.Empty;
            if (order.Price != 0 || order.Stop != 0)
            {
                var stopStr = order.Stop == 0 ? "" : $" stop {order.Stop.ToStringInvariant()}";
                var limitStr = order.Price == 0 ? "" : $" limit {order.Price.ToStringInvariant()}";
                stopLimit = $" at{stopStr}{limitStr}";
            }

            Log.Trace($"TradierBrokerage.TradierPlaceOrder(): {order.Type} to {order.Direction} " +
                $"{order.Quantity.ToStringInvariant()} units of {order.Symbol}{stopLimit}"
            );

            var response = PlaceOrder(
                order.Classification,
                order.Direction,
                order.Symbol,
                order.Quantity,
                order.Price,
                order.Stop,
                order.OptionSymbol,
                order.Type,
                order.Duration,
                out var rawContent
                );

            // if no errors, add to our open orders collection
            if (response != null && response.Errors.Errors.IsNullOrEmpty() && response.Order.Id != 0)
            {
                Log.Trace($"TradierBrokerage.TradierPlaceOrder(): order submitted successfully: {response.Order.Id}");

                order.QCOrder.BrokerId.Add(response.Order.Id.ToStringInvariant());

                if (isSubmittedEvent)
                {
                    // If this is not a cross order, send the submitted event to Lean.
                    // For cross orders, we should not send the submitted event to Lean as they are handled differently.
                    OnOrderEvent(new OrderEvent(order.QCOrder, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.Submitted });
                }

                // mark this in our open orders before we submit so it's gauranteed to be there when we poll for updates
                UpdateCachedOpenOrder(response.Order.Id, new TradierOrderDetailed
                {
                    Id = response.Order.Id,
                    Quantity = order.Quantity,
                    Status = TradierOrderStatus.Submitted,
                    Symbol = order.Symbol,
                    Type = order.Type,
                    TransactionDate = DateTime.Now,
                    AverageFillPrice = 0m,
                    Class = order.Classification,
                    CreatedDate = DateTime.Now,
                    Direction = order.Direction,
                    Duration = order.Duration,
                    LastFillPrice = 0m,
                    LastFillQuantity = 0m,
                    Legs = new List<TradierOrderLeg>(),
                    NumberOfLegs = 0,
                    Price = order.Price,
                    QuantityExecuted = 0m,
                    RemainingQuantity = order.Quantity,
                    StopPrice = order.Stop
                });
            }
            else
            {
                // invalidate the order, bad request
                OnOrderEvent(new OrderEvent(order.QCOrder, DateTime.UtcNow, OrderFee.Zero)
                { Status = OrderStatus.Invalid });

                string message = rawContent;
                if (response != null && response.Errors != null && !response.Errors.Errors.IsNullOrEmpty())
                {
                    message = "Order " + order.QCOrder.Id + ": " + string.Join(Environment.NewLine, response.Errors.Errors);
                }

                // send this error through to the console
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "OrderError", message));

                // if we weren't given a broker ID, make an async request to fetch it and set the broker ID property on the qc order
                if (response == null || response.Order == null || response.Order.Id == 0)
                {
                    Task.Run(() =>
                    {
                        if (!TryGetIntradayAndPendingOrders(out var intradayAndPendingOrders, RequestPurpose.OrderIdLookup))
                        {
                            return;
                        }

                        var orders = intradayAndPendingOrders
                            .Where(x => x.Status == TradierOrderStatus.Rejected)
                            .Where(x => DateTime.UtcNow - x.TransactionDate < TimeSpan.FromSeconds(2));

                        var recentOrder = orders.OrderByDescending(x => x.TransactionDate).FirstOrDefault(x => x.Symbol == order.Symbol && x.Quantity == order.Quantity && x.Direction == order.Direction && x.Type == order.Type);
                        if (recentOrder == null)
                        {
                            // some orders (e.g. invalid symbol) can be rejected with an error message only, for these we cannot obtain a Tradier order id
                            Log.Error("TradierBrokerage.TradierPlaceOrder(): Unable to resolve rejected Tradier order id for QC order: " + order.QCOrder.Id);
                            return;
                        }

                        order.QCOrder.BrokerId.Add(recentOrder.Id.ToStringInvariant());
                        Log.Trace("TradierBrokerage.TradierPlaceOrder(): Successfully resolved missing order ID: " + recentOrder.Id);
                    });
                }

                return null;
            }

            return response;
        }

        /// <summary>
        /// Checks for fill events by polling FetchOrders for pending orders and diffing against the last orders seen
        /// </summary>
        private void CheckForFills()
        {
            // reentrance guard
            if (!Monitor.TryEnter(_fillLock))
            {
                return;
            }

            try
            {
                if (!TryGetIntradayAndPendingOrders(out var intradayAndPendingOrders, RequestPurpose.FillPolling))
                {
                    return;
                }

                var updatedOrders = intradayAndPendingOrders.ToDictionary(x => x.Id);

                // loop over our cache of orders looking for changes in status for fill quantities
                foreach (var cachedOrder in _cachedOpenOrdersByTradierOrderID)
                {
                    TradierOrder updatedOrder;
                    var hasUpdatedOrder = updatedOrders.TryGetValue(cachedOrder.Key, out updatedOrder);
                    if (hasUpdatedOrder)
                    {
                        // determine if the order has been updated and produce fills accordingly
                        if (ProcessPotentiallyUpdatedOrder(cachedOrder.Value, updatedOrder) && !OrderIsClosed(updatedOrder))
                        {
                            // if the order is still open, update the cached value
                            UpdateCachedOpenOrder(cachedOrder.Key, updatedOrder);
                        }
                        continue;
                    }

                    // if we made it here this may be a canceled order via another portal, so we need to figure this one
                    // out with its own rest call, do this async to not block this thread
                    if (!_reentranceGuardByTradierOrderID.Add(cachedOrder.Key))
                    {
                        // we don't want to reenter this task, so we'll use a hashset to keep track of what orders are currently in there
                        continue;
                    }

                    var cachedOrderLocal = cachedOrder;
                    Task.Run(() =>
                    {
                        try
                        {
                            var updatedOrderLocal = GetOrder(cachedOrderLocal.Key);
                            if (updatedOrderLocal == null)
                            {
                                Log.Error($"TradierBrokerage.CheckForFills(): Unable to locate order {cachedOrderLocal.Key} in cached open orders.");
                                throw new InvalidOperationException("TradierBrokerage.CheckForFills(): GetOrder() return null response");
                            }
                            if (updatedOrderLocal.Id != cachedOrderLocal.Key)
                            {
                                return;
                            }

                            lock (_fillLock)
                            {
                                if (!_cachedOpenOrdersByTradierOrderID.TryGetValue(cachedOrderLocal.Key, out var currentCachedOrder))
                                {
                                    return;
                                }

                                if (ProcessPotentiallyUpdatedOrder(currentCachedOrder, updatedOrderLocal) && !OrderIsClosed(updatedOrderLocal))
                                {
                                    UpdateCachedOpenOrder(cachedOrderLocal.Key, updatedOrderLocal);
                                }
                            }
                        }
                        catch (Exception err)
                        {
                            Log.Error(err);
                            OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "PendingOrderNotReturned",
                                "An error occurred while trying to resolve fill events from Tradier orders: " + err));
                        }
                        finally
                        {
                            // signal that we've left the task
                            _reentranceGuardByTradierOrderID.Remove(cachedOrderLocal.Key);
                        }
                    });
                }

                // if we get order updates for orders we're unaware of we need to bail, this can corrupt the algorithm state
                var unknownOrderIDs = updatedOrders.Where(IsUnknownOrderID).ToHashSet(x => x.Key);
                unknownOrderIDs.ExceptWith(_verifiedUnknownTradierOrderIDs);
                if (_unknownTradierOrderIDs.TryBeginVerification(unknownOrderIDs))
                {
                    // wait a second and then check the order provider to see if we have these broker IDs, maybe they came in later (ex, symbol denied for short trading)
                    Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(t =>
                    {
                        var localUnknownTradierOrderIDs = _unknownTradierOrderIDs.ToHashSet();
                        try
                        {
                            // one of these can be an order we're placing, we only learn its id from the response
                            if (Volatile.Read(ref _pendingOrderPlacements) > 0)
                            {
                                Log.Trace("TradierBrokerage.CheckForFills(): Order placement in flight, the next poll rechecks the missing brokerage IDs: " + string.Join(",", localUnknownTradierOrderIDs));
                                return;
                            }

                            // verify we don't have them in the order provider
                            Log.Trace("TradierBrokerage.CheckForFills(): Verifying missing brokerage IDs: " + string.Join(",", localUnknownTradierOrderIDs));
                            List<long> stillUnknownOrderIDs = [];
                            foreach (var unknownOrderID in localUnknownTradierOrderIDs)
                            {
                                var leanOrders = _orderProvider?.GetOrdersByBrokerageId(unknownOrderID);
                                if (leanOrders.IsNullOrEmpty())
                                {
                                    stillUnknownOrderIDs.Add(unknownOrderID);
                                }
                            }
                            // without an order provider (data queue handler only mode) no order can be ours,
                            // so don't treat orders placed externally in the account as an error
                            if (_orderProvider != null && stillUnknownOrderIDs.Count > 0)
                            {
                                if (!TryGetIntradayAndPendingOrders(out var intradayOrders, RequestPurpose.OrderIdLookup))
                                {
                                    // leave these ids unverified so the next poll rechecks them
                                    return;
                                }

                                // fetch all rejected intraday orders within the last minute, we're going to exclude rejected orders from the error
                                // condition. We pull the orders every couple of seconds, so an older rejection can't be one of ours
                                var recentOrders = intradayOrders.Where(x => x.Status == TradierOrderStatus.Rejected)
                                    .Where(x => DateTime.UtcNow - x.TransactionDate < TimeSpan.FromMinutes(1)).ToHashSet(x => x.Id);

                                // remove recently rejected orders, sometimes we'll get updates for these but we've already marked them as rejected
                                stillUnknownOrderIDs.RemoveAll(x => recentOrders.Contains(x));

                                // the remaining ones were placed outside of the algorithm
                                var unknownOrders = intradayOrders.ToDictionary(x => x.Id);
                                HashSet<long> notAcceptedOrderIDs = [];
                                HashSet<long> unprocessableOrderIDs = [];
                                // the fill polling diffs the cached orders, hold its lock so it can't see one we're still setting up
                                lock (_fillLock)
                                {
                                    foreach (var stillUnknownOrderID in stillUnknownOrderIDs)
                                    {
                                        // a placement that finished since the poll flagged it has the id cached or on its Lean order by now
                                        if (_cachedOpenOrdersByTradierOrderID.ContainsKey(stillUnknownOrderID)
                                            || !_orderProvider.GetOrdersByBrokerageId(stillUnknownOrderID).IsNullOrEmpty())
                                        {
                                            continue;
                                        }

                                        if (!unknownOrders.TryGetValue(stillUnknownOrderID, out var unknownOrder))
                                        {
                                            // we don't have the details of the order, so we can't offer it to the algorithm
                                            unprocessableOrderIDs.Add(stillUnknownOrderID);
                                            continue;
                                        }

                                        switch (HandleBrokerageSideOrder(unknownOrder))
                                        {
                                            case BrokerageSideOrderResult.NotAccepted:
                                                notAcceptedOrderIDs.Add(stillUnknownOrderID);
                                                break;

                                            case BrokerageSideOrderResult.Unprocessable:
                                                unprocessableOrderIDs.Add(stillUnknownOrderID);
                                                break;
                                        }
                                        // verified as soon as it's offered: should a later order fail, this one isn't offered again
                                        _verifiedUnknownTradierOrderIDs.Add(stillUnknownOrderID);
                                    }
                                }

                                // declining an order placed outside of the algorithm is a valid outcome, like the other brokerages we only log it
                                if (notAcceptedOrderIDs.Count > 0)
                                {
                                    Log.Trace("TradierBrokerage.CheckForFills(): Orders placed outside of the algorithm were not accepted by it: " + string.Join(", ", notAcceptedOrderIDs));
                                }

                                // an order we can't offer is worth a warning, the account holds an order Lean can't see; it doesn't stop the algorithm
                                if (unprocessableOrderIDs.Count > 0)
                                {
                                    var ids = string.Join(", ", unprocessableOrderIDs);
                                    Log.Error("TradierBrokerage.CheckForFills(): Unable to process the orders placed outside of the algorithm: " + ids);
                                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "UnprocessableOrderId",
                                        $"Tradier order id(s) {ids} were placed outside of the algorithm and are not supported, so they will not be tracked."));
                                }
                            }

                            // add these to the verified list so we don't check them again, the reported ones included: their outcome won't change
                            foreach (var unknownTradierOrderID in localUnknownTradierOrderIDs)
                            {
                                _verifiedUnknownTradierOrderIDs.Add(unknownTradierOrderID);
                            }
                            Log.Trace("TradierBrokerage.CheckForFills(): Verified all missing brokerage IDs.");
                        }
                        catch (Exception err)
                        {
                            // the ids stay unverified, so the next poll fires a new task for them
                            Log.Error(err);
                            OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "UnknownIdResolution", "An error occurred while trying to resolve unknown Tradier order IDs: " + err));
                        }
                        finally
                        {
                            _unknownTradierOrderIDs.EndVerification();
                        }
                    });
                }

                OnMessage(BrokerageMessageEvent.Reconnected("Tradier's API is available again."));
            }
            catch (Exception err)
            {
                Log.Error(err);
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "CheckForFillsError", "An error occurred while checking for fills: " + err));
            }
            finally
            {
                Monitor.Exit(_fillLock);
            }
        }

        private bool IsUnknownOrderID(KeyValuePair<long, TradierOrder> x)
        {
            // we don't have it in our local cache
            return !_cachedOpenOrdersByTradierOrderID.ContainsKey(x.Key)
                // the transaction happened after we initialized, make sure they're in the same time zone
                && x.Value.TransactionDate.ToUniversalTime() > _initializationDateTime.ToUniversalTime()
                // we don't have a record of it in our last 10k filled orders
                && !_filledTradierOrderIDs.Contains(x.Key);
        }

        /// <summary>
        /// Handles an order that was placed directly in the brokerage account, outside of the algorithm.
        /// The algorithm's brokerage message handler decides whether it takes ownership of the order, if it does
        /// we start tracking it so we emit its order events just like we do for the orders we placed ourselves.
        /// </summary>
        /// <param name="brokerageSideOrder">The Tradier order the algorithm is unaware of</param>
        /// <returns>The outcome of offering the order to the algorithm</returns>
        private BrokerageSideOrderResult HandleBrokerageSideOrder(TradierOrder brokerageSideOrder)
        {
            if (!TryConvertOrder(brokerageSideOrder, out var leanOrder))
            {
                return BrokerageSideOrderResult.Unprocessable;
            }

            // the transaction handler only normalizes a New status to Submitted when it accepts the order, an already
            // closed one would be registered in its terminal state and the events we replay for it dropped
            leanOrder.Status = OrderStatus.New;
            OnNewBrokerageOrderNotification(new NewBrokerageOrderNotificationEventArgs(leanOrder));
            if (leanOrder.Id == 0)
            {
                return BrokerageSideOrderResult.NotAccepted;
            }

            StartTrackingBrokerageSideOrder(brokerageSideOrder, leanOrder);
            return BrokerageSideOrderResult.Tracked;
        }

        private bool TryConvertOrder(TradierOrder order, out Order leanOrder)
        {
            try
            {
                leanOrder = ConvertOrder(order);
            }
            catch (Exception err)
            {
                Log.Error(err, $"failed to convert Tradier order {order.Id}");
                leanOrder = null;
                return false;
            }

            // ConvertOrder reads the stop price with GetOrder, which returns a blank order when that request fails
            if (leanOrder is StopMarketOrder { StopPrice: 0 } or StopLimitOrder { StopPrice: 0 })
            {
                Log.Error($"TradierBrokerage.TryConvertOrder(): could not fetch the stop price of Tradier order {order.Id}");
                leanOrder = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Caches an order the algorithm accepted and emits its submission plus any fills and final status it already has
        /// </summary>
        private void StartTrackingBrokerageSideOrder(TradierOrder brokerageSideOrder, Order leanOrder)
        {
            // cache the order with no execution progress before emitting anything: the regular fill detection diffs the
            // real state against it, emitting the fills and the final status it might already have. Should we fail past
            // this point, the fill polling picks up from here
            var isClosed = OrderIsClosed(brokerageSideOrder);
            var cachedOrder = new TradierCachedOpenOrder(new TradierOrder
            {
                Id = brokerageSideOrder.Id,
                Direction = brokerageSideOrder.Direction,
                RemainingQuantity = brokerageSideOrder.Quantity,
                // we are about to report it as submitted, a live order keeps its status so we don't report a change that never happened
                Status = isClosed ? TradierOrderStatus.Submitted : brokerageSideOrder.Status
            });
            _cachedOpenOrdersByTradierOrderID[brokerageSideOrder.Id] = cachedOrder;

            OnOrderEvent(new OrderEvent(leanOrder, DateTime.UtcNow, OrderFee.Zero, "Order was submitted outside Lean")
            { Status = OrderStatus.Submitted });

            // this drops the order from the cache if it's closed
            if (ProcessPotentiallyUpdatedOrder(cachedOrder, brokerageSideOrder) && !OrderIsClosed(brokerageSideOrder))
            {
                cachedOrder.Order = brokerageSideOrder;
            }
        }

        private bool ProcessPotentiallyUpdatedOrder(TradierCachedOpenOrder cachedOrder, TradierOrder updatedOrder)
        {
            if (updatedOrder.QuantityExecuted < cachedOrder.Order.QuantityExecuted)
            {
                return false;
            }

            if ((updatedOrder.Status is TradierOrderStatus.Open or TradierOrderStatus.Submitted) && updatedOrder.QuantityExecuted > 0)
            {
                updatedOrder.Status = updatedOrder.RemainingQuantity == 0 ? TradierOrderStatus.Filled : TradierOrderStatus.PartiallyFilled;
            }

            // Lean only applies fills carried by a fill status, so a closed order that executed part of its quantity
            // has to report that fill before its final status
            if (OrderIsClosed(updatedOrder) && updatedOrder.Status != TradierOrderStatus.Filled
                && updatedOrder.QuantityExecuted > cachedOrder.Order.QuantityExecuted)
            {
                var partiallyFilledOrder = new TradierOrder
                {
                    Id = updatedOrder.Id,
                    Direction = updatedOrder.Direction,
                    Status = TradierOrderStatus.PartiallyFilled,
                    QuantityExecuted = updatedOrder.QuantityExecuted,
                    RemainingQuantity = updatedOrder.RemainingQuantity,
                    LastFillPrice = updatedOrder.LastFillPrice
                };
                ProcessPotentiallyUpdatedOrder(cachedOrder, partiallyFilledOrder);
                cachedOrder.Order = partiallyFilledOrder;
            }

            // check for fills or status changes, for either fire a fill event
            if (updatedOrder.RemainingQuantity != cachedOrder.Order.RemainingQuantity
             || ConvertStatus(updatedOrder.Status) != ConvertStatus(cachedOrder.Order.Status))
            {
                var leanOrderStatus = ConvertStatus(updatedOrder.Status);
                // get original QC order by brokerage id
                if (!TryGetOrRemoveCrossZeroOrder(updatedOrder.Id.ToStringInvariant(), leanOrderStatus, out var qcOrder))
                {
                    qcOrder = _orderProvider.GetOrdersByBrokerageId(updatedOrder.Id)?.SingleOrDefault();
                }

                if (qcOrder == null)
                {
                    throw new Exception($"Lean order not found for brokerage id: {updatedOrder.Id}");
                }

                var orderFee = OrderFee.Zero;
                var fill = new OrderEvent(qcOrder, DateTime.UtcNow, orderFee, "Tradier Fill Event")
                {
                    Status = leanOrderStatus,
                    // this is guaranteed to be wrong in the event we have multiple fills within our polling interval,
                    // we're able to partially cope with the fill quantity by diffing the previous info vs current info
                    // but the fill price will always be the most recent fill, so if we have two fills with 1/10 of a second
                    // we'll get the latter fill price, so for large orders this can lead to inconsistent state
                    FillPrice = updatedOrder.LastFillPrice,
                    FillQuantity = (int)(updatedOrder.QuantityExecuted - cachedOrder.Order.QuantityExecuted)
                };

                if (!string.IsNullOrEmpty(updatedOrder.ReasonDescription))
                {
                    fill.Message = updatedOrder.ReasonDescription;
                }

                // flip the quantity on sell actions
                if (IsShort(updatedOrder.Direction))
                {
                    fill.FillQuantity *= -1;
                }

                if (!cachedOrder.EmittedOrderFee)
                {
                    cachedOrder.EmittedOrderFee = true;
                    var security = _securityProvider.GetSecurity(qcOrder.Symbol);
                    fill.OrderFee = security.FeeModel.GetOrderFee(
                        new OrderFeeParameters(security, qcOrder));
                }

                if (leanOrderStatus == OrderStatus.Filled
                    && TryGetUpdateCrossZeroOrderQuantity(qcOrder, out var placedQuantity) && placedQuantity != qcOrder.Quantity)
                {
                    cachedOrder.Order = updatedOrder;
                    _filledTradierOrderIDs.Add(updatedOrder.Id);

                    if (fill.FillQuantity != 0)
                    {
                        fill.Status = OrderStatus.PartiallyFilled;
                        OnOrderEvent(fill);
                    }

                    switch (cachedOrder.DecideClosingLeg(qcOrder))
                    {
                        case CrossZeroClosingDecision.CancelOpeningLeg:
                            ResolvePendingCrossZeroClosingLeg(updatedOrder.Id, qcOrder, cancelOpeningLeg: true);
                            break;

                        case CrossZeroClosingDecision.ReleaseOpeningLeg:
                            ResolvePendingCrossZeroClosingLeg(updatedOrder.Id, qcOrder, cancelOpeningLeg: false);
                            break;
                    }

                    return true;
                }

                if (OrderIsClosed(updatedOrder) && !cachedOrder.TryClaimClose())
                {
                    return true;
                }

                // if we filled the order and have another contingent order waiting, submit it
                if (!TryHandleRemainingCrossZeroOrder(qcOrder, fill))
                {
                    OnOrderEvent(fill);
                }
            }

            // remove from open orders since it's now closed
            if (OrderIsClosed(updatedOrder) && !cachedOrder.HasPendingCrossZeroDecision)
            {
                _filledTradierOrderIDs.Add(updatedOrder.Id);
                _cachedOpenOrdersByTradierOrderID.TryRemove(updatedOrder.Id, out _);
            }

            return true;
        }

        private void ResolvePendingCrossZeroClosingLeg(long tradierOrderId, Order qcOrder, bool cancelOpeningLeg)
        {
            _cachedOpenOrdersByTradierOrderID.TryRemove(tradierOrderId, out _);

            if (cancelOpeningLeg)
            {
                var canceledEvent = new OrderEvent(qcOrder, DateTime.UtcNow, OrderFee.Zero, "Tradier Order Event")
                {
                    Status = OrderStatus.Canceled
                };
                if (!TryHandleRemainingCrossZeroOrder(qcOrder, canceledEvent))
                {
                    OnOrderEvent(canceledEvent);
                }
                return;
            }

            // The closing fill was already emitted when observed; suppress the duplicate PartiallyFilled event
            // that Brokerage.TryHandleRemainingCrossZeroOrder emits while still releasing the opening leg.
            var releaseEvent = new OrderEvent(qcOrder, DateTime.UtcNow, OrderFee.Zero) { Status = OrderStatus.Filled };
            _suppressedCrossZeroOrderEvent = releaseEvent;
            try
            {
                TryHandleRemainingCrossZeroOrder(qcOrder, releaseEvent);
            }
            finally
            {
                _suppressedCrossZeroOrderEvent = null;
            }
        }

        private void UpdateCachedOpenOrder(long key, TradierOrder updatedOrder)
        {
            TradierCachedOpenOrder cachedOpenOrder;
            if (_cachedOpenOrdersByTradierOrderID.TryGetValue(key, out cachedOpenOrder))
            {
                cachedOpenOrder.Order = updatedOrder;
            }
            else
            {
                _cachedOpenOrdersByTradierOrderID[key] = new TradierCachedOpenOrder(updatedOrder);
            }
        }

        #endregion IBrokerage implementation

        #region Conversion routines

        /// <summary>
        /// Returns true if the specified order is considered open, otherwise false
        /// </summary>
        protected static bool OrderIsOpen(TradierOrder order)
        {
            return order.Status != TradierOrderStatus.Filled
                && order.Status != TradierOrderStatus.Canceled
                && order.Status != TradierOrderStatus.Expired
                && order.Status != TradierOrderStatus.Rejected;
        }

        /// <summary>
        /// Returns true if the specified order is considered close, otherwise false
        /// </summary>
        protected static bool OrderIsClosed(TradierOrder order)
        {
            return !OrderIsOpen(order);
        }

        /// <summary>
        /// Returns true if the specified tradier order direction represents a short position
        /// </summary>
        protected static bool IsShort(TradierOrderDirection direction)
        {
            switch (direction)
            {
                case TradierOrderDirection.Sell:
                case TradierOrderDirection.SellShort:
                case TradierOrderDirection.SellToOpen:
                case TradierOrderDirection.SellToClose:
                    return true;

                case TradierOrderDirection.Buy:
                case TradierOrderDirection.BuyToCover:
                case TradierOrderDirection.BuyToClose:
                case TradierOrderDirection.BuyToOpen:
                case TradierOrderDirection.None:
                    return false;

                default:
                    throw new ArgumentOutOfRangeException("direction", direction, null);
            }
        }

        /// <summary>
        /// Converts the specified tradier order into a qc order.
        /// The 'task' will have a value if we needed to issue a rest call for the stop price, otherwise it will be null
        /// </summary>
        protected Order ConvertOrder(TradierOrder order)
        {
            // these convert to several Lean orders, one per leg, which we don't track yet
            if (order.Class is TradierOrderClass.Multileg or TradierOrderClass.Combo
                or TradierOrderClass.Oto or TradierOrderClass.Oco or TradierOrderClass.Otoco)
            {
                throw new NotSupportedException($"The Tradier order class {order.Class} is not supported.");
            }

            Order qcOrder;

            var symbol = _symbolMapper.GetLeanSymbol(order.Class == TradierOrderClass.Option ? order.OptionSymbol : order.Symbol);
            var quantity = ConvertQuantity(order);
            var time = order.TransactionDate;
            var properties = new TradierOrderProperties();

            switch (order.Type)
            {
                case TradierOrderType.Limit:
                    qcOrder = new LimitOrder(symbol, quantity, order.Price, time, properties: properties);
                    if (order.Duration == TradierOrderDuration.Pre || order.Duration == TradierOrderDuration.Post)
                    {
                        properties.OutsideRegularTradingHours = true;
                    }
                    break;

                case TradierOrderType.Market:
                    qcOrder = new MarketOrder(symbol, quantity, time, properties: properties);
                    break;

                case TradierOrderType.StopMarket:
                    qcOrder = new StopMarketOrder(symbol, quantity, GetOrder(order.Id).StopPrice, time, properties: properties);
                    break;

                case TradierOrderType.StopLimit:
                    qcOrder = new StopLimitOrder(symbol, quantity, GetOrder(order.Id).StopPrice, order.Price, time, properties: properties);
                    break;

                //case TradierOrderType.Credit:
                //case TradierOrderType.Debit:
                //case TradierOrderType.Even:
                default:
                    throw new NotImplementedException("The Tradier order type " + order.Type + " is not implemented.");
            }

            qcOrder.Status = ConvertStatus(order.Status);
            qcOrder.BrokerId.Add(order.Id.ToStringInvariant());
            //qcOrder.ContingentId =
            qcOrder.Properties.TimeInForce = ConvertTimeInForce(order.Duration);
            return qcOrder;
        }

        /// <summary>
        /// Converts the qc order type into a tradier order type
        /// </summary>
        protected static TradierOrderType ConvertOrderType(OrderType type)
        {
            switch (type)
            {
                case OrderType.Market:
                    return TradierOrderType.Market;

                case OrderType.Limit:
                    return TradierOrderType.Limit;

                case OrderType.StopMarket:
                    return TradierOrderType.StopMarket;

                case OrderType.StopLimit:
                    return TradierOrderType.StopLimit;

                default:
                    throw new ArgumentOutOfRangeException("type", type, null);
            }
        }

        /// <summary>
        /// Converts the tradier order duration into a qc order time in force
        /// </summary>
        private static TimeInForce ConvertTimeInForce(TradierOrderDuration duration)
        {
            switch (duration)
            {
                case TradierOrderDuration.GTC:
                    return TimeInForce.GoodTilCanceled;

                case TradierOrderDuration.Day:
                case TradierOrderDuration.Pre:
                case TradierOrderDuration.Post:
                    return TimeInForce.Day;

                default:
                    throw new ArgumentOutOfRangeException(nameof(duration), $"Unsupported order duration: {duration}");
            }
        }

        /// <summary>
        /// Converts the tradier order status into a qc order status
        /// </summary>
        protected OrderStatus ConvertStatus(TradierOrderStatus status)
        {
            switch (status)
            {
                case TradierOrderStatus.Filled:
                    return OrderStatus.Filled;

                case TradierOrderStatus.Canceled:
                    return OrderStatus.Canceled;

                case TradierOrderStatus.Open:
                case TradierOrderStatus.Submitted:
                    return OrderStatus.Submitted;

                case TradierOrderStatus.Expired:
                case TradierOrderStatus.Rejected:
                    return OrderStatus.Invalid;

                case TradierOrderStatus.Pending:
                    return OrderStatus.New;

                case TradierOrderStatus.PartiallyFilled:
                    return OrderStatus.PartiallyFilled;

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Converts the qc order status into a tradier order status
        /// </summary>
        protected TradierOrderStatus ConvertStatus(OrderStatus status)
        {
            switch (status)
            {
                case OrderStatus.New:
                    return TradierOrderStatus.Pending;

                case OrderStatus.Submitted:
                    return TradierOrderStatus.Submitted;

                case OrderStatus.PartiallyFilled:
                    return TradierOrderStatus.PartiallyFilled;

                case OrderStatus.Filled:
                    return TradierOrderStatus.Filled;

                case OrderStatus.Canceled:
                    return TradierOrderStatus.Canceled;

                case OrderStatus.None:
                    return TradierOrderStatus.Pending;

                case OrderStatus.Invalid:
                    return TradierOrderStatus.Rejected;

                default:
                    throw new ArgumentOutOfRangeException("status", status, null);
            }
        }

        /// <summary>
        /// Converts the tradier order quantity into a qc quantity
        /// </summary>
        /// <remarks>
        /// Tradier quantities are always positive and use the direction to denote +/-, where as qc
        /// order quantities determine the direction
        /// </remarks>
        protected int ConvertQuantity(TradierOrder order)
        {
            switch (order.Direction)
            {
                case TradierOrderDirection.Buy:
                case TradierOrderDirection.BuyToCover:
                case TradierOrderDirection.BuyToClose:
                case TradierOrderDirection.BuyToOpen:
                    return (int)order.Quantity;

                case TradierOrderDirection.SellShort:
                case TradierOrderDirection.Sell:
                case TradierOrderDirection.SellToOpen:
                case TradierOrderDirection.SellToClose:
                    return -(int)order.Quantity;

                case TradierOrderDirection.None:
                    return 0;

                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        /// <summary>
        /// Converts the tradier position into a qc holding
        /// </summary>
        protected Holding ConvertHolding(TradierPosition position)
        {
            var symbol = _symbolMapper.GetLeanSymbol(position.Symbol);

            var averagePrice = position.CostBasis / position.Quantity;
            if (TradierSymbolMapper.SupportedOptionTypes.Contains(symbol.SecurityType))
            {
                var multiplier = _symbolPropertiesDatabase.GetSymbolProperties(
                        symbol.ID.Market,
                        symbol,
                        symbol.SecurityType,
                        _algorithm.Portfolio.CashBook.AccountCurrency)
                    .ContractMultiplier;

                averagePrice /= multiplier;
            }

            return new Holding
            {
                Symbol = symbol,
                AveragePrice = averagePrice,
                CurrencySymbol = "$",
                MarketPrice = 0m, //--> GetAccountHoldings does a call to GetQuotes to fill this data in
                Quantity = position.Quantity
            };
        }

        /// <summary>
        /// Converts the QC order direction to a tradier order direction
        /// </summary>
        protected static TradierOrderDirection ConvertDirection(OrderDirection direction, SecurityType securityType, decimal holdingQuantity)
        {
            // Equity codes: buy, buy_to_cover, sell, sell_short
            // Option codes: buy_to_open, buy_to_close, sell_to_open, sell_to_close
            // Tradier has 4 types of orders for this: buy/sell/buy to cover and sell short.

            var position = GetOrderPosition(direction, holdingQuantity);
            return position switch
            {
                // Increasing existing long position or opening new long position from zero
                OrderPosition.BuyToOpen => TradierSymbolMapper.SupportedOptionTypes.Contains(securityType) ? TradierOrderDirection.BuyToOpen : TradierOrderDirection.Buy,

                // Decreasing existing short position or opening new short position from zero
                OrderPosition.SellToOpen => TradierSymbolMapper.SupportedOptionTypes.Contains(securityType) ? TradierOrderDirection.SellToOpen : TradierOrderDirection.SellShort,

                // Buying from an existing short position (reducing, closing or flipping)
                OrderPosition.BuyToClose => TradierSymbolMapper.SupportedOptionTypes.Contains(securityType) ? TradierOrderDirection.BuyToClose : TradierOrderDirection.BuyToCover,

                // Selling from an existing long position (reducing, closing or flipping)
                OrderPosition.SellToClose => TradierSymbolMapper.SupportedOptionTypes.Contains(securityType) ? TradierOrderDirection.SellToClose : TradierOrderDirection.Sell,

                // This should never happen
                _ => TradierOrderDirection.None
            };
        }

        /// <summary>
        /// Converts the qc order duration into a tradier order duration
        /// </summary>
        protected static TradierOrderDuration GetOrderDuration(Order order, ISecurityProvider securityProvider)
        {
            if ((order.Properties as TradierOrderProperties)?.OutsideRegularTradingHours ?? false)
            {
                var exchangeTimeZone = securityProvider.GetSecurity(order.Symbol).Exchange.TimeZone;
                var now = DateTime.UtcNow.ConvertFromUtc(exchangeTimeZone);

                if (PreMarketSession.Contains(now.TimeOfDay))
                {
                    return TradierOrderDuration.Pre;
                }

                if (PostMarketSession.Contains(now.TimeOfDay))
                {
                    return TradierOrderDuration.Post;
                }
            }

            if (order.TimeInForce is GoodTilCanceledTimeInForce)
            {
                return TradierOrderDuration.GTC;
            }

            if (order.TimeInForce is DayTimeInForce)
            {
                return TradierOrderDuration.Day;
            }

            throw new ArgumentOutOfRangeException();
        }

        /// <summary>
        /// Converts the qc order type into a tradier order type
        /// </summary>
        protected static TradierOrderType ConvertOrderType(Order order)
        {
            switch (order.Type)
            {
                case OrderType.Market:
                    return TradierOrderType.Market;

                case OrderType.Limit:
                    return TradierOrderType.Limit;

                case OrderType.StopMarket:
                    return TradierOrderType.StopMarket;

                case OrderType.StopLimit:
                    return TradierOrderType.StopLimit;

                default:
                    throw new ArgumentOutOfRangeException("type", order.Type, order.Type + " not supported");
            }
        }

        /// <summary>
        /// Converts a LEAN security type to a Tradier order class
        /// </summary>
        private static TradierOrderClass ConvertSecurityType(SecurityType securityType)
        {
            switch (securityType)
            {
                case SecurityType.Equity:
                    return TradierOrderClass.Equity;

                case SecurityType.Option:
                case SecurityType.IndexOption:
                    return TradierOrderClass.Option;

                default:
                    throw new NotSupportedException($"Unsupported security type: {securityType}");
            }
        }

        /// <summary>
        /// Gets the stop price used in API calls with tradier from the specified qc order instance
        /// </summary>
        protected static decimal GetStopPrice(Order order)
        {
            var stopm = order as StopMarketOrder;
            if (stopm != null)
            {
                return stopm.StopPrice;
            }
            var stopl = order as StopLimitOrder;
            if (stopl != null)
            {
                return stopl.StopPrice;
            }
            return 0;
        }

        /// <summary>
        /// Gets the limit price used in API calls with tradier from the specified qc order instance
        /// </summary>
        /// <param name="order"></param>
        /// <returns></returns>
        protected static decimal GetLimitPrice(Order order)
        {
            var limit = order as LimitOrder;
            if (limit != null)
            {
                return limit.LimitPrice;
            }
            var stopl = order as StopLimitOrder;
            if (stopl != null)
            {
                return stopl.LimitPrice;
            }
            return 0;
        }

        #endregion Conversion routines

        /// <summary>
        /// Initailze the instance of this class
        /// </summary>
        private void Initialize(string wssUrl,
            string accountId, string accessToken, bool useSandbox, IAlgorithm algorithm,
            IOrderProvider orderProvider, ISecurityProvider securityProvider, IDataAggregator aggregator)
        {
            if (IsInitialized)
            {
                return;
            }
            var restClient = new RestClient(useSandbox ? _restApiSandboxUrl : _restApiUrl);
            base.Initialize(wssUrl, new WebSocketClientWrapper(), restClient, null, null);
            _algorithm = algorithm;
            _orderProvider = orderProvider;
            _securityProvider = securityProvider;
            _aggregator = aggregator;
            _useSandbox = useSandbox;
            _accountId = accountId;

            RestClient.AddDefaultHeader("Accept", "application/json");
            RestClient.AddDefaultHeader("Authorization", $"Bearer {accessToken}");

            var subscriptionManager = new EventBasedDataQueueHandlerSubscriptionManager();
            subscriptionManager.SubscribeImpl += (symbols, _) => Subscribe(symbols);
            subscriptionManager.UnsubscribeImpl += (symbols, _) => Unsubscribe(symbols);
            SubscriptionManager = subscriptionManager;

            _cachedOpenOrdersByTradierOrderID = new ConcurrentDictionary<long, TradierCachedOpenOrder>();

            // we can poll orders once a second in sandbox and twice a second in production
            var interval = _useSandbox ? 1000 : 500;

            // Tradier limits, per minute and per access token (https://docs.tradier.com/docs/rate-limiting):
            var requestsPerMinute = _useSandbox ? 55 : 110;
            _rateLimitNextRequest = new Dictionary<TradierApiRequestType, RateGate>
            {
                { TradierApiRequestType.Data, new RateGate(requestsPerMinute, TimeSpan.FromMinutes(1))},
                { TradierApiRequestType.Standard, new RateGate(requestsPerMinute, TimeSpan.FromMinutes(1))},
                { TradierApiRequestType.Orders, new RateGate(55, TimeSpan.FromMinutes(1))},
            };

            _orderFillTimer = new Timer(state => CheckForFills(), null, interval, interval);
            WebSocket.Error += (sender, error) =>
            {
                if (!WebSocket.IsOpen)
                {
                    // on error we clear our state, on Open we will re susbscribe
                    _subscribedTickers.Clear();
                    _streamSession = null;
                }
            };
            ValidateSubscription();
            
            // Initialize the symbol mapper with the GetUnderlyingAssetByBrokerageSymbol function
            _symbolMapper = new TradierSymbolMapper(GetUnderlyingAssetByBrokerageSymbol);
            _subscribedTickers = new SubscribedTickerMap(_symbolMapper);

            _subscribeThead = new Thread(() =>
            {
                Log.Trace("TradierBrokerage(): Starting subscription thread");
                while (true)
                {
                    // let's wait for any subscription update request
                    var handles = new WaitHandle[] { _subscribeProcedure, _cancellationTokenSource.Token.WaitHandle };
                    WaitHandle.WaitAny(handles, GetSubscriptionRefreshTimeout(DateTime.UtcNow));
                    if (_cancellationTokenSource.IsCancellationRequested)
                    {
                        Log.Trace("TradierBrokerage(): Subscription thread ended");
                        return;
                    }

                    // send subscriptions every X seconds, we will aggregate requests during this time
                    // this is useful for options where we add/remove multiple symbols in the chain sequencially
                    var subscribeCountDown = 10;
                    while (subscribeCountDown-- > 0)
                    {
                        if (_cancellationTokenSource.Token.WaitHandle.WaitOne(Time.GetSecondUnevenWait(1000)))
                        {
                            Log.Trace("TradierBrokerage(): Subscription thread ended");
                            return;
                        }
                    }
                    // clear flag, any new requesst after this will wait X seconds
                    // This allows us to avoid race conditions, the API session we will use bellow will not be refreshed until X seconds past as minimum
                    _subscribeProcedure.Reset();

                    try
                    {
                        SendSubscribeMessage();
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex);
                    }
                }
            })
            { IsBackground = true };
            _subscribeThead.Start();

            DeploymentDetailsHelper.Add("tradier-use-sandbox", useSandbox.ToStringInvariant());
            DeploymentDetailsHelper.Add("tradier-account-id", accountId);
        }

        private readonly HashSet<string> ErrorsDuringMarketHours = new HashSet<string>
        {
            "CheckForFillsError", "UnknownIdResolution", "ContingentOrderError", "NullResponse", "PendingOrderNotReturned"
        };

        private class ContingentOrderQueue
        {
            /// <summary>
            /// The original order produced by the algorithm
            /// </summary>
            public readonly Order QCOrder;

            /// <summary>
            /// A queue of contingent orders to be placed after fills
            /// </summary>
            public readonly Queue<TradierPlaceOrderRequest> Contingents;

            public ContingentOrderQueue(Order qcOrder, params TradierPlaceOrderRequest[] contingents)
            {
                QCOrder = qcOrder;
                Contingents = new Queue<TradierPlaceOrderRequest>(contingents);
            }

            /// <summary>
            /// Dequeues the next contingent order, or null if there are none left
            /// </summary>
            public TradierPlaceOrderRequest Next()
            {
                if (Contingents.Count == 0)
                {
                    return null;
                }
                return Contingents.Dequeue();
            }
        }

        private enum CrossZeroClosingDecision
        {
            Defer,
            ReleaseOpeningLeg,
            CancelOpeningLeg
        }

        private class TradierCachedOpenOrder
        {
            private readonly object _cancelSync = new();
            private int _cancelsInFlight;
            private Order _pendingCrossZeroOrder;
            private bool _closingDecisionMade;

            public bool EmittedOrderFee;
            public volatile bool CancelPending;
            public TradierOrder Order;

            public TradierCachedOpenOrder(TradierOrder order)
            {
                Order = order;
            }

            public bool HasPendingCrossZeroDecision
            {
                get
                {
                    lock (_cancelSync)
                    {
                        return _pendingCrossZeroOrder != null;
                    }
                }
            }

            public bool TryBeginCancel()
            {
                lock (_cancelSync)
                {
                    if (_closingDecisionMade)
                    {
                        return false;
                    }

                    _cancelsInFlight++;
                    return true;
                }
            }

            public void CompleteCancel(bool registeredInFlight, bool cancelAccepted, out Order pendingCrossZeroOrder, out bool cancelOpeningLeg)
            {
                pendingCrossZeroOrder = null;
                cancelOpeningLeg = false;

                lock (_cancelSync)
                {
                    if (cancelAccepted)
                    {
                        CancelPending = true;
                    }

                    if (registeredInFlight)
                    {
                        _cancelsInFlight--;
                    }

                    if (_pendingCrossZeroOrder == null || _closingDecisionMade)
                    {
                        return;
                    }

                    if (CancelPending)
                    {
                        _closingDecisionMade = true;
                        pendingCrossZeroOrder = _pendingCrossZeroOrder;
                        _pendingCrossZeroOrder = null;
                        cancelOpeningLeg = true;
                    }
                    else if (registeredInFlight && _cancelsInFlight == 0)
                    {
                        _closingDecisionMade = true;
                        pendingCrossZeroOrder = _pendingCrossZeroOrder;
                        _pendingCrossZeroOrder = null;
                    }
                }
            }

            public CrossZeroClosingDecision DecideClosingLeg(Order qcOrder)
            {
                lock (_cancelSync)
                {
                    if (_closingDecisionMade)
                    {
                        return CrossZeroClosingDecision.Defer;
                    }

                    if (CancelPending)
                    {
                        _closingDecisionMade = true;
                        return CrossZeroClosingDecision.CancelOpeningLeg;
                    }

                    if (_cancelsInFlight > 0)
                    {
                        _pendingCrossZeroOrder = qcOrder;
                        return CrossZeroClosingDecision.Defer;
                    }

                    _closingDecisionMade = true;
                    return CrossZeroClosingDecision.ReleaseOpeningLeg;
                }
            }

            public bool TryClaimClose()
            {
                lock (_cancelSync)
                {
                    if (_closingDecisionMade)
                    {
                        return false;
                    }

                    _closingDecisionMade = true;
                    _pendingCrossZeroOrder = null;
                    return true;
                }
            }

            /// <summary>
            /// Whether this is the active order of the given security, the one a new order for that security has to
            /// replace. Tradier lists an option order under its underlying's ticker, so the order class is part of the
            /// match. An order waiting for Tradier to confirm its cancellation is not active any more: it stays cached
            /// only until the fill polling sees it closed
            /// </summary>
            public bool IsActiveFor(TradierOrderClass orderClass, string ticker)
            {
                return !CancelPending && Order.Class == orderClass
                    && string.Equals(Order.Symbol, ticker, StringComparison.OrdinalIgnoreCase);
            }
        }

        private class TradierPlaceOrderRequest
        {
            public readonly Order QCOrder;
            public readonly TradierOrderClass Classification;
            public readonly TradierOrderDirection Direction;
            public readonly string Symbol;
            public decimal Quantity;
            public decimal Price;
            public decimal Stop;
            public readonly string OptionSymbol;
            public TradierOrderType Type;
            public TradierOrderDuration Duration;

            public TradierPlaceOrderRequest(Order order, decimal orderQuantity, TradierOrderClass classification, decimal holdingQuantity, OrderType orderType, ISymbolMapper symbolMapper, ISecurityProvider securityProvider)
            {
                QCOrder = order;
                Classification = classification;

                if (TradierSymbolMapper.SupportedOptionTypes.Contains(order.SecurityType))
                {
                    OptionSymbol = symbolMapper.GetBrokerageSymbol(order.Symbol);
                    Symbol = symbolMapper.GetBrokerageSymbol(order.Symbol.Underlying);
                }
                else
                {
                    Symbol = symbolMapper.GetBrokerageSymbol(order.Symbol);
                }

                Direction = ConvertDirection(order.Direction, order.SecurityType, holdingQuantity);
                Quantity = Math.Abs(orderQuantity);
                Price = GetLimitPrice(order);
                Stop = GetStopPrice(order);
                Type = ConvertOrderType(orderType);
                Duration = GetOrderDuration(order, securityProvider);
            }

            public void ConvertStopOrderTypes()
            {
                // when this is a contingent order we'll want to convert stop types into their base order type
                if (Type == TradierOrderType.StopMarket)
                {
                    Type = TradierOrderType.Market;
                    Stop = 0m;
                }
                else if (Type == TradierOrderType.StopLimit)
                {
                    Type = TradierOrderType.Limit;
                    Stop = 0m;
                }
            }
        }

        private class ModulesReadLicenseRead : Api.RestResponse
        {
            [JsonProperty(PropertyName = "license")]
            public string License;
            [JsonProperty(PropertyName = "organizationId")]
            public string OrganizationId;
        }

        /// <summary>
        /// Validate the user of this project has permission to be using it via our web API.
        /// </summary>
        private static void ValidateSubscription()
        {
            try
            {
                const int productId = 185;
                var userId = Globals.UserId;
                var token = Globals.UserToken;
                var organizationId = Globals.OrganizationID;
                // Verify we can authenticate with this user and token
                var api = new ApiConnection(userId, token);
                if (!api.Connected)
                {
                    throw new ArgumentException("Invalid api user id or token, cannot authenticate subscription.");
                }
                // Compile the information we want to send when validating
                var information = new Dictionary<string, object>()
                {
                    {"productId", productId},
                    {"machineName", System.Environment.MachineName},
                    {"userName", System.Environment.UserName},
                    {"domainName", System.Environment.UserDomainName},
                    {"os", System.Environment.OSVersion}
                };
                // IP and Mac Address Information
                try
                {
                    var interfaceDictionary = new List<Dictionary<string, object>>();
                    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up))
                    {
                        var interfaceInformation = new Dictionary<string, object>();
                        // Get UnicastAddresses
                        var addresses = nic.GetIPProperties().UnicastAddresses
                            .Select(uniAddress => uniAddress.Address)
                            .Where(address => !IPAddress.IsLoopback(address)).Select(x => x.ToString());
                        // If this interface has non-loopback addresses, we will include it
                        if (!addresses.IsNullOrEmpty())
                        {
                            interfaceInformation.Add("unicastAddresses", addresses);
                            // Get MAC address
                            interfaceInformation.Add("MAC", nic.GetPhysicalAddress().ToString());
                            // Add Interface name
                            interfaceInformation.Add("name", nic.Name);
                            // Add these to our dictionary
                            interfaceDictionary.Add(interfaceInformation);
                        }
                    }
                    information.Add("networkInterfaces", interfaceDictionary);
                }
                catch (Exception)
                {
                    // NOP, not necessary to crash if fails to extract and add this information
                }
                // Include our OrganizationId is specified
                if (!string.IsNullOrEmpty(organizationId))
                {
                    information.Add("organizationId", organizationId);
                }
                var request = new RestRequest("modules/license/read", Method.POST) { RequestFormat = DataFormat.Json };
                request.AddParameter("application/json", JsonConvert.SerializeObject(information), ParameterType.RequestBody);
                api.TryRequest(request, out ModulesReadLicenseRead result);
                if (!result.Success)
                {
                    throw new InvalidOperationException($"Request for subscriptions from web failed, Response Errors : {string.Join(',', result.Errors)}");
                }

                var encryptedData = result.License;
                // Decrypt the data we received
                DateTime? expirationDate = null;
                long? stamp = null;
                bool? isValid = null;
                if (encryptedData != null)
                {
                    // Fetch the org id from the response if we are null, we need it to generate our validation key
                    if (string.IsNullOrEmpty(organizationId))
                    {
                        organizationId = result.OrganizationId;
                    }
                    // Create our combination key
                    var password = $"{token}-{organizationId}";
                    var key = SHA256.HashData(Encoding.UTF8.GetBytes(password));
                    // Split the data
                    var info = encryptedData.Split("::");
                    var buffer = Convert.FromBase64String(info[0]);
                    var iv = Convert.FromBase64String(info[1]);
                    // Decrypt our information
                    using var aes = new AesManaged();
                    var decryptor = aes.CreateDecryptor(key, iv);
                    using var memoryStream = new MemoryStream(buffer);
                    using var cryptoStream = new CryptoStream(memoryStream, decryptor, CryptoStreamMode.Read);
                    using var streamReader = new StreamReader(cryptoStream);
                    var decryptedData = streamReader.ReadToEnd();
                    if (!decryptedData.IsNullOrEmpty())
                    {
                        var jsonInfo = JsonConvert.DeserializeObject<JObject>(decryptedData);
                        expirationDate = jsonInfo["expiration"]?.Value<DateTime>();
                        isValid = jsonInfo["isValid"]?.Value<bool>();
                        stamp = jsonInfo["stamped"]?.Value<int>();
                    }
                }
                // Validate our conditions
                if (!expirationDate.HasValue || !isValid.HasValue || !stamp.HasValue)
                {
                    throw new InvalidOperationException("Failed to validate subscription.");
                }

                var nowUtc = DateTime.UtcNow;
                var timeSpan = nowUtc - Time.UnixTimeStampToDateTime(stamp.Value);
                if (timeSpan > TimeSpan.FromHours(12))
                {
                    throw new InvalidOperationException("Invalid API response.");
                }
                if (!isValid.Value)
                {
                    throw new ArgumentException($"Your subscription is not valid, please check your product subscriptions on our website.");
                }
                if (expirationDate < nowUtc)
                {
                    throw new ArgumentException($"Your subscription expired {expirationDate}, please renew in order to use this product.");
                }
            }
            catch (Exception e)
            {
                Log.Error($"ValidateSubscription(): Failed during validation, shutting down. Error : {e.Message}");
                System.Environment.Exit(1);
            }
        }

        /// <summary>
        /// We refresh 4 am new york, pre market open
        /// </summary>
        public static TimeSpan GetSubscriptionRefreshTimeout(DateTime utcTime)
        {
            var nyTime = utcTime.ConvertFromUtc(TimeZones.NewYork);
            if (nyTime.TimeOfDay < TimeSpan.FromHours(4))
            {
                return TimeSpan.FromHours(4) - nyTime.TimeOfDay;
            }
            return (nyTime.AddDays(1).Date - nyTime) + TimeSpan.FromHours(4);
        }
    }
}
