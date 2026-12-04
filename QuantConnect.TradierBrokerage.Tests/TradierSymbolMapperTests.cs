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

using System;
using NUnit.Framework;
using QuantConnect.Brokerages.Tradier;

namespace QuantConnect.Tests.Brokerages.Tradier
{
    [TestFixture]
    public class TradierSymbolMapperTests
    {
        private TradierSymbolMapper _symbolMapper;
        private static TestCaseData[] TestParameters
        {
            get
            {
                return new[]
                {
                    // Basic equity and index symbols
                    new TestCaseData(Symbols.AAPL, "AAPL"),
                    new TestCaseData(Symbols.SPX, "SPX"),
                    new TestCaseData(Symbol.Create("VIX", SecurityType.Index, Market.USA), "VIX"),
                    
                    // Equity options
                    new TestCaseData(Symbol.CreateOption("QQQ", Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Put, 350m, new DateTime(2025, 7, 25)), "QQQ250725P00350000"),
                    new TestCaseData(Symbol.CreateOption("SPY", Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Call, 410m, new DateTime(2021, 3, 19)), "SPY210319C00410000"),
                    new TestCaseData(Symbol.CreateOption("AAPL", Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Call, 150m, new DateTime(2025, 1, 17)), "AAPL250117C00150000"),
                    
                    // Index options - including SPX and SPXW weeklies
                    new TestCaseData(Symbol.CreateOption(Symbols.SPX, "SPX", Market.USA, SecurityType.IndexOption.DefaultOptionStyle(), OptionRight.Call, 5900m, new DateTime(2025, 7, 25)), "SPX250725C05900000"),
                    new TestCaseData(Symbol.CreateOption(Symbols.SPX, "SPXW", Market.USA, SecurityType.IndexOption.DefaultOptionStyle(), OptionRight.Call, 5900m, new DateTime(2025, 7, 25)), "SPXW250725C05900000"),
                    new TestCaseData(Symbol.CreateOption(Symbol.Create("VIX", SecurityType.Index, Market.USA), "VIX", Market.USA, SecurityType.IndexOption.DefaultOptionStyle(), OptionRight.Put, 25m, new DateTime(2025, 8, 20)), "VIX250820P00025000"),
                    
                    // Dot ticker symbols and their options
                    new TestCaseData(Symbol.Create("BRK.B", SecurityType.Equity, Market.USA), "BRK/B"),
                    new TestCaseData(Symbol.CreateOption(Symbol.Create("BRK.B", SecurityType.Equity, Market.USA), Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Call, 455.0m , new DateTime(2025, 9, 12)), "BRKB250912C00455000"),                
                };
            }
        }

        [OneTimeSetUp]
        public void Setup()
        {
            _symbolMapper = new TradierSymbolMapper(GetMockUnderlyingAsset);
        }

        private string GetMockUnderlyingAsset(string brokerageSymbol) => brokerageSymbol switch
        {
            "BRKB250912C00455000" => "BRK/B",
            "SPX250117C04500000" => "SPX", 
            "SPXW250117C04500000" => "SPXW",
            "VIX250117C00025000" => "VIX",
            "QQQ250725P00350000" => "QQQ",
            "SPY210319C00410000" => "SPY",
            "AAPL250117C00150000" => "AAPL",
            "GOOGL270319C00290000" => "GOOGL",
            "GOOG270319C00290000" => "GOOG",
            "SQQQ2270115C00018000" => "SQQQ",
            "GOOGL1270319C00290000" => "GOOGL",
            "WMI270319C00100000" => "WM",
            "WM270319C00100000" => "WM",
            _ => throw new NotImplementedException($"{nameof(TradierSymbolMapperTests)}.{nameof(GetMockUnderlyingAsset)}: Add mapping for test brokerage symbol '{brokerageSymbol}'")
        };

        [Test, TestCaseSource(nameof(TestParameters))]
        public void ReturnsCorrectLeanSymbol(Symbol expectedLeanSymbol, string brokerSymbol)
        {
            Assert.AreEqual(expectedLeanSymbol, _symbolMapper.GetLeanSymbol(brokerSymbol));
        }

        [Test, TestCaseSource(nameof(TestParameters))]
        public void ReturnsCorrectBrokerageSymbol(Symbol leanSymbol, string expectedBrokerSymbol)
        {
            Assert.AreEqual(expectedBrokerSymbol, _symbolMapper.GetBrokerageSymbol(leanSymbol));
        }

        // The SID keeps the ticker an equity first listed under: GOOGL's is GOOG and GOOG's is GOOCV.
        // Tradier roots an equity option on the underlying's ticker today.
        [TestCase("GOOGL", "GOOGL270319C00290000")]
        [TestCase("GOOG", "GOOG270319C00290000")]
        public void MapsOptionOnRenamedUnderlyingByItsCurrentTicker(string underlyingTicker, string expectedBrokerSymbol)
        {
            TestGlobals.Initialize();
            var underlying = Symbol.Create(underlyingTicker, SecurityType.Equity, Market.USA);
            Assert.AreNotEqual(underlyingTicker, underlying.ID.Symbol);

            var option = Symbol.CreateOption(underlying, Market.USA, OptionStyle.American, OptionRight.Call, 290m, new DateTime(2027, 3, 19));
            Assert.AreEqual(expectedBrokerSymbol, _symbolMapper.GetBrokerageSymbol(option));

            var leanSymbol = _symbolMapper.GetLeanSymbol(expectedBrokerSymbol);
            Assert.AreEqual(option, leanSymbol);
            Assert.AreEqual(underlyingTicker, leanSymbol.Underlying.Value);
        }

        // An underlying without a mapped SID can't resolve another ticker: its option keeps the one it was created with
        [Test]
        public void MapsOptionOnUnmappedUnderlyingByItsOwnTicker()
        {
            TestGlobals.Initialize();
            var option = Symbol.CreateOption("GOOG", Market.USA, OptionStyle.American, OptionRight.Call, 290m, new DateTime(2027, 3, 19), mapSymbol: false);
            Assert.AreEqual("GOOG270319C00290000", _symbolMapper.GetBrokerageSymbol(option));
        }

        // An option created with a root of its own (an adjusted contract) trades under it, which names another contract than the standard root
        [TestCase("SQQQ", "SQQQ2", 18, 2027, 1, 15, "SQQQ2270115C00018000")]
        [TestCase("GOOGL", "GOOGL1", 290, 2027, 3, 19, "GOOGL1270319C00290000")]
        public void KeepsTheOptionsOwnRoot(string underlyingTicker, string root, decimal strike, int year, int month, int day, string expectedBrokerSymbol)
        {
            TestGlobals.Initialize();
            var underlying = Symbol.Create(underlyingTicker, SecurityType.Equity, Market.USA);
            var option = Symbol.CreateOption(underlying, root, Market.USA, OptionStyle.American, OptionRight.Call, strike, new DateTime(year, month, day));
            Assert.AreEqual(expectedBrokerSymbol, _symbolMapper.GetBrokerageSymbol(option));
        }

        // Tradier can name the underlying by its new ticker while the option root is still a former one (WMI on WM, until the
        // root moves too): that's the standard contract, which trades under the symbol Tradier lists until then
        [Test]
        public void KeepsTheListedSymbolOfAnOptionUnderAFormerTickerOfTheUnderlying()
        {
            TestGlobals.Initialize();
            var symbolMapper = new TradierSymbolMapper(GetMockUnderlyingAsset);
            var underlying = Symbol.Create("WM", SecurityType.Equity, Market.USA);
            var option = Symbol.CreateOption(underlying, Market.USA, OptionStyle.American, OptionRight.Call, 100m, new DateTime(2027, 3, 19));
            Assert.AreEqual("WM270319C00100000", symbolMapper.GetBrokerageSymbol(option));

            // Before the option root moves
            Assert.AreEqual(option, symbolMapper.GetLeanSymbol("WMI270319C00100000"));
            Assert.AreEqual("WMI270319C00100000", symbolMapper.GetBrokerageSymbol(option));

            // After it moves
            Assert.AreEqual(option, symbolMapper.GetLeanSymbol("WM270319C00100000"));
            Assert.AreEqual("WM270319C00100000", symbolMapper.GetBrokerageSymbol(option));
        }
    }
}