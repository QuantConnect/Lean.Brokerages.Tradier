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

using Moq;
using NUnit.Framework;
using QuantConnect.Brokerages;
using QuantConnect.Brokerages.Tradier;
using System;

namespace QuantConnect.Tests.Brokerages.Tradier
{
    [TestFixture]
    public class SubscribedTickerMapTests
    {
        [Test]
        public void TryAddWhenTickerChangedAfterAddReplacesTicker()
        {
            // Arrange
            var option = CreateOption("GOOGL");
            var symbolMapper = new Mock<ISymbolMapper>();
            symbolMapper.Setup(x => x.GetBrokerageSymbol(option)).Returns("GOOG270319C00290000");
            var subscribedTickers = new SubscribedTickerMap(symbolMapper.Object);
            subscribedTickers.TryAdd(option);
            symbolMapper.Setup(x => x.GetBrokerageSymbol(option)).Returns("GOOGL270319C00290000");

            // Act
            var isAdded = subscribedTickers.TryAdd(option);

            // Assert
            Assert.That(isAdded, Is.True);
            Assert.That(subscribedTickers.GetTickers(), Is.EqualTo(new[] { "GOOGL270319C00290000" }));
        }

        [Test]
        public void TryRemoveWhenTickerChangedAfterAddRemovesAddedTicker()
        {
            // Arrange
            var option = CreateOption("GOOGL");
            var symbolMapper = new Mock<ISymbolMapper>();
            symbolMapper.Setup(x => x.GetBrokerageSymbol(option)).Returns("GOOG270319C00290000");
            var subscribedTickers = new SubscribedTickerMap(symbolMapper.Object);
            subscribedTickers.TryAdd(option);
            symbolMapper.Setup(x => x.GetBrokerageSymbol(option)).Returns("GOOGL270319C00290000");

            // Act
            var isRemoved = subscribedTickers.TryRemove(option);

            // Assert
            Assert.That(isRemoved, Is.True);
            Assert.That(subscribedTickers.GetTickers(), Is.Empty);
        }

        [Test]
        public void TryAddWhenTickerIsHeldByAnotherSymbolKeepsBothSymbols()
        {
            // Arrange
            var googlOption = CreateOption("GOOGL");
            var googOption = CreateOption("GOOG");
            var symbolMapper = new Mock<ISymbolMapper>();
            symbolMapper.Setup(x => x.GetBrokerageSymbol(googlOption)).Returns("GOOG270319C00290000");
            symbolMapper.Setup(x => x.GetBrokerageSymbol(googOption)).Returns("GOOCV270319C00290000");
            var subscribedTickers = new SubscribedTickerMap(symbolMapper.Object);
            subscribedTickers.TryAdd(googlOption);
            subscribedTickers.TryAdd(googOption);
            symbolMapper.Setup(x => x.GetBrokerageSymbol(googOption)).Returns("GOOG270319C00290000");

            // Act
            var isAdded = subscribedTickers.TryAdd(googOption);

            // Assert
            Assert.That(isAdded, Is.False);
            subscribedTickers.TryGetLeanSymbol("GOOG270319C00290000", out var googTickerSymbol);
            subscribedTickers.TryGetLeanSymbol("GOOCV270319C00290000", out var goocvTickerSymbol);
            Assert.That(googTickerSymbol, Is.EqualTo(googlOption));
            Assert.That(goocvTickerSymbol, Is.EqualTo(googOption));
        }

        [Test]
        public void ClearWhenSymbolsAreAddedRemovesAllTickers()
        {
            // Arrange
            var option = CreateOption("GOOGL");
            var symbolMapper = new Mock<ISymbolMapper>();
            symbolMapper.Setup(x => x.GetBrokerageSymbol(option)).Returns("GOOGL270319C00290000");
            var subscribedTickers = new SubscribedTickerMap(symbolMapper.Object);
            subscribedTickers.TryAdd(option);

            // Act
            subscribedTickers.Clear();

            // Assert
            Assert.That(subscribedTickers.GetTickers(), Is.Empty);
            Assert.That(subscribedTickers.TryRemove(option), Is.False);
        }

        private static Symbol CreateOption(string underlyingTicker)
        {
            TestGlobals.Initialize();
            var underlying = Symbol.Create(underlyingTicker, SecurityType.Equity, Market.USA);
            return Symbol.CreateOption(underlying, Market.USA, OptionStyle.American, OptionRight.Call, 290m, new DateTime(2027, 3, 19));
        }
    }
}
