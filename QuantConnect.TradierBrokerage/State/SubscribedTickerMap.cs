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

using System.Collections.Generic;
using System.Threading;

namespace QuantConnect.Brokerages.Tradier
{
    /// <summary>
    /// The Lean symbols subscribed to the Tradier stream and the ticker each one is subscribed under, readable both ways.
    /// One lock keeps the directions in step, and a symbol has one ticker at a time
    /// </summary>
    public class SubscribedTickerMap
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, Symbol> _symbolByTicker = [];
        private readonly Dictionary<Symbol, string> _tickerBySymbol = [];
        private readonly ISymbolMapper _symbolMapper;

        /// <summary>
        /// Creates a new instance
        /// </summary>
        /// <param name="symbolMapper">Gives the Tradier ticker of a Lean symbol</param>
        public SubscribedTickerMap(ISymbolMapper symbolMapper)
        {
            _symbolMapper = symbolMapper;
        }

        /// <summary>
        /// Adds a symbol under its Tradier ticker. A ticker the symbol had before is replaced
        /// </summary>
        /// <param name="symbol">The Lean symbol</param>
        /// <returns>True when the ticker was added, false when the ticker is already in the map</returns>
        public bool TryAdd(Symbol symbol)
        {
            var ticker = _symbolMapper.GetBrokerageSymbol(symbol);
            lock (_lock)
            {
                if (_symbolByTicker.TryAdd(ticker, symbol))
                {
                    if (_tickerBySymbol.Remove(symbol, out var previousTicker))
                    {
                        _symbolByTicker.Remove(previousTicker);
                    }

                    _tickerBySymbol[symbol] = ticker;

                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Removes a symbol and the ticker it was added under
        /// </summary>
        /// <param name="symbol">The Lean symbol</param>
        /// <returns>True when the symbol was in the map</returns>
        public bool TryRemove(Symbol symbol)
        {
            lock (_lock)
            {
                if (_tickerBySymbol.Remove(symbol, out var ticker))
                {
                    _symbolByTicker.Remove(ticker);

                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Gets the Lean symbol added under a Tradier ticker
        /// </summary>
        /// <param name="ticker">The Tradier ticker</param>
        /// <param name="symbol">The Lean symbol, null when the ticker is not in the map</param>
        /// <returns>True when the ticker is in the map</returns>
        public bool TryGetLeanSymbol(string ticker, out Symbol symbol)
        {
            lock (_lock)
            {
                return _symbolByTicker.TryGetValue(ticker, out symbol);
            }
        }

        /// <summary>
        /// Gets the Tradier tickers in the map
        /// </summary>
        public List<string> GetTickers()
        {
            lock (_lock)
            {
                return [.. _symbolByTicker.Keys];
            }
        }

        /// <summary>
        /// Removes all symbols and tickers
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _symbolByTicker.Clear();
                _tickerBySymbol.Clear();
            }
        }
    }
}
