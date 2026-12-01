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

namespace QuantConnect.Brokerages.Tradier
{
    /// <summary>
    /// What a request to Tradier is made for, it decides how the request reports that Tradier is unavailable after its retries
    /// </summary>
    public enum RequestPurpose
    {
        /// <summary>
        /// A request made once, Tradier being unavailable is an error
        /// </summary>
        Default,

        /// <summary>
        /// The orders read of the fill polling, which repeats it by itself. Tradier being unavailable is a disconnection,
        /// and the fill polling reports the reconnection once it processes the orders again
        /// </summary>
        FillPolling,

        /// <summary>
        /// A background read of the orders that looks up an order id. It doesn't report the connection state,
        /// Tradier being unavailable is a warning
        /// </summary>
        OrderIdLookup
    }
}
