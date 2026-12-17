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
using QuantConnect.Orders;
using QuantConnect.Interfaces;

namespace QuantConnect.Tests.Brokerages.Tradier
{
    public class CustomStopLimitOrderTestParameters : StopLimitOrderTestParameters
    {
        public CustomStopLimitOrderTestParameters(Symbol symbol, decimal highLimit, decimal lowLimit, IOrderProperties properties = null)
            : base(symbol, highLimit, lowLimit, properties)
        {
        }

        public override bool ModifyOrderToFill(IBrokerage brokerage, Order order, decimal lastMarketPrice)
        {
            var isModified = base.ModifyOrderToFill(brokerage, order, lastMarketPrice);

            // the part of an order crossing zero that opens the new position is placed at this limit once the first part
            // has filled, and the test doesn't move it anymore: keep the limit on the side of the market where it fills
            var stopPrice = ((StopLimitOrder)order).StopPrice;
            order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields
            {
                LimitPrice = Math.Round(stopPrice * (order.Quantity > 0 ? 1.02m : 0.98m), 2)
            }));

            return isModified;
        }
    }
}
