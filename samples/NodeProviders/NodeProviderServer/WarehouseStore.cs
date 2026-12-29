// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;

namespace NodeProviderServer
{
    /// <summary>
    /// One article of the warehouse.
    /// </summary>
    /// <param name="Number">The article number, the key of the record.</param>
    /// <param name="Price">The price.</param>
    /// <param name="Stock">The number of pieces in stock.</param>
    internal sealed record Article(string Number, double Price, uint Stock);

    /// <summary>
    /// The backend of the raw tier: a store of plain records that knows nothing about
    /// OPC UA. A real application has a database or a remote service here.
    /// </summary>
    internal sealed class WarehouseStore
    {
        /// <summary>
        /// The article numbers.
        /// </summary>
        public IReadOnlyList<string> GetNumbers()
        {
            lock (m_lock)
            {
                return [.. m_articles.Keys];
            }
        }

        /// <summary>
        /// Finds an article.
        /// </summary>
        public bool TryGet(string number, [NotNullWhen(true)] out Article? article)
        {
            lock (m_lock)
            {
                return m_articles.TryGetValue(number, out article);
            }
        }

        /// <summary>
        /// Replaces the stock of an article after an inventory.
        /// </summary>
        /// <returns>Whether the article exists.</returns>
        public bool TrySetStock(string number, uint stock)
        {
            lock (m_lock)
            {
                if (!m_articles.TryGetValue(number, out Article? article))
                {
                    return false;
                }
                m_articles[number] = article with { Stock = stock };
                return true;
            }
        }

        /// <summary>
        /// Takes pieces from the stock.
        /// </summary>
        /// <returns>Whether the article exists and enough pieces were in stock.</returns>
        public bool TryWithdraw(string number, uint quantity, out uint remaining)
        {
            lock (m_lock)
            {
                if (!m_articles.TryGetValue(number, out Article? article) || article.Stock < quantity)
                {
                    remaining = article?.Stock ?? 0;
                    return false;
                }
                remaining = article.Stock - quantity;
                m_articles[number] = article with { Stock = remaining };
                return true;
            }
        }

        private readonly Lock m_lock = new();
        private readonly SortedDictionary<string, Article> m_articles = new(
            new[]
            {
                new Article("A-100", 12.5, 40),
                new Article("A-200", 3.75, 250),
                new Article("B-100", 99.0, 5)
            }.ToDictionary(article => article.Number),
            System.StringComparer.Ordinal);
    }
}
