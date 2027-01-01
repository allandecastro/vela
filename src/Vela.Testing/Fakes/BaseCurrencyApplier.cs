using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xrm.Sdk;

namespace Vela.Testing
{
    /// <summary>
    /// Computes the base-currency columns Dataverse maintains for every money column: <c>&lt;column&gt;_base</c> =
    /// value / <c>exchangerate</c>, with the record's <c>exchangerate</c> taken from its <c>transactioncurrencyid</c>
    /// (Learn: Transaction Currency table). The platform computes them in the main operation (verified live
    /// 2026-12-06, vela#749): absent from Target at PreValidation and PreOperation, recomputed when the amount or the
    /// currency changes, and a value a plugin writes to them is overwritten.
    /// </summary>
    /// <remarks>
    /// Applies only when the record's currency is a seeded <c>transactioncurrency</c> row with an
    /// <c>exchangerate</c>; otherwise the record keeps the values it was given, as before. A seeded record gets the
    /// values it lacks (<see cref="FillSeeded"/>), as an existing record on Dataverse has them. Not modelled: the default
    /// currency of a record created without one, a later change of a currency's rate, and rounding to the column's
    /// precision.
    /// </remarks>
    internal static class BaseCurrencyApplier
    {
        internal const string CurrencyColumn = "transactioncurrencyid";
        internal const string ExchangeRateColumn = "exchangerate";
        internal const string CurrencyTable = "transactioncurrency";
        private const string BaseSuffix = "_base";

        // Recomputes the base columns of `record` (the row about to be stored) after a write of `written`. `previous`
        // is the stored row before an Update (null on Create). Leaves the row as given when the record has no
        // resolvable rate.
        internal static void Apply(Entity record, Entity written, Entity? previous, Func<Guid, Entity?> currency)
        {
            if (!Applies(record, currency))
            {
                return;
            }

            // The platform owns these columns: a value written to them is replaced (verified live). Restored before the
            // rate is read, so a written exchangerate is not taken for the record's.
            foreach (string key in written.Attributes.Keys.Where(IsComputed).ToList())
            {
                if (previous != null && previous.Contains(key))
                {
                    record[key] = previous[key];
                }
                else
                {
                    record.Attributes.Remove(key);
                }
            }

            bool currencyChanged = previous == null || written.Contains(CurrencyColumn);
            decimal rate = Rate(record, currencyChanged, currency)!.Value;
            record[ExchangeRateColumn] = rate;
            foreach (string column in RecomputedMoneyColumns(record, written, previous, currencyChanged))
            {
                record[column + BaseSuffix] = record.GetAttributeValue<Money>(column) is Money value
                    ? new Money(value.Value / rate)
                    : null;
            }
        }

        // A seeded record: an existing row on Dataverse already holds its base values and rate, so Seed fills the ones
        // the caller left out (vela#819), from the record's own exchangerate when it is a positive decimal, else its
        // currency's. A value the caller set is kept, so a test can still arrange an inconsistent row on purpose.
        // Nothing happens until the currency has a rate; Seed calls this for the rows it stores and, when it stores a
        // currency, for the seeded rows that point at it, so the order of the setup does not matter.
        internal static void FillSeeded(Entity record, Func<Guid, Entity?> currency)
        {
            if (!Applies(record, currency))
            {
                return;
            }

            decimal rate = record.GetAttributeValue<object>(ExchangeRateColumn) is decimal given && given > 0
                ? given
                : CurrencyRate(currency(CurrencyOf(record)!.Value))!.Value;
            if (!record.Contains(ExchangeRateColumn))
            {
                record[ExchangeRateColumn] = rate;
            }

            foreach (string column in record.Attributes.Keys.Where(key => !IsComputed(key)).ToList())
            {
                if (record.GetAttributeValue<object>(column) is Money value && !record.Contains(column + BaseSuffix))
                {
                    record[column + BaseSuffix] = new Money(value.Value / rate);
                }
            }
        }

        // The PostOperation Target as the platform hands it over (verified live): a base or rate a pre stage wrote is
        // gone, and the computed columns are added. On Create, each money column's base and the exchange rate; on an
        // Update of the amount, the changed money columns' bases; on an Update of the currency, every money column of
        // the record, its base and the exchange rate.
        internal static void ShapePostOperationTarget(Entity target, Entity? previous, Entity post)
        {
            List<string> added = AddedToTarget(target, previous, post).ToList();
            foreach (string key in target.Attributes.Keys.Where(IsComputed).ToList())
            {
                target.Attributes.Remove(key);
            }

            foreach (string column in added)
            {
                target[column] = EntityValues.CloneValue(post.GetAttributeValue<object>(column));
            }
        }

        private static IEnumerable<string> AddedToTarget(Entity target, Entity? previous, Entity post)
        {
            bool currencyChanged = previous == null || target.Contains(CurrencyColumn);
            // The money columns themselves: on an Update of the currency the platform adds them; otherwise they are
            // the ones the Target already sends, and re-adding them changes nothing.
            List<string> money = RecomputedMoneyColumns(post, target, previous, currencyChanged).ToList();
            IEnumerable<string> added = money.Concat(money.Select(column => column + BaseSuffix));
            return currencyChanged ? added.Concat(new[] { ExchangeRateColumn }) : added;
        }

        // Whether the stored record carries a rate this applier computed from, i.e. Apply ran for it.
        internal static bool Applies(Entity record, Func<Guid, Entity?> currency) =>
            CurrencyOf(record) is Guid id && CurrencyRate(currency(id)) != null;

        // The currency a record points at. Read as an object: on a transactioncurrency row the same column is its
        // primary key, a Guid (an early-bound currency always sets it), not a lookup.
        internal static Guid? CurrencyOf(Entity record) =>
            record.GetAttributeValue<object>(CurrencyColumn) is EntityReference reference ? reference.Id : null;

        private static decimal? Rate(Entity record, bool currencyChanged, Func<Guid, Entity?> currency)
        {
            if (CurrencyOf(record) is not Guid id)
            {
                return null;
            }

            decimal? currencyRate = CurrencyRate(currency(id));
            if (currencyRate == null)
            {
                return null;
            }

            // An Update that keeps the currency keeps the record's rate; a new currency brings its own.
            return !currencyChanged && record.GetAttributeValue<object>(ExchangeRateColumn) is decimal kept && kept > 0
                ? kept
                : currencyRate;
        }

        private static decimal? CurrencyRate(Entity? currency) =>
            currency?.GetAttributeValue<object>(ExchangeRateColumn) is decimal rate && rate > 0 ? rate : null;

        // The money columns whose base is recomputed: every money column of the record when the currency is new,
        // otherwise those the write sets (a cleared one included, recognised by its stored value or base).
        private static IEnumerable<string> RecomputedMoneyColumns(Entity record, Entity written, Entity? previous, bool currencyChanged)
        {
            IEnumerable<string> candidates = currencyChanged && previous != null
                ? record.Attributes.Keys
                : written.Attributes.Keys;
            return candidates
                .Where(key => !IsComputed(key))
                .Where(key => record.GetAttributeValue<object>(key) is Money
                    || (previous != null && (previous.GetAttributeValue<object>(key) is Money || previous.Contains(key + BaseSuffix))))
                .ToList();
        }

        private static bool IsComputed(string key) =>
            key.EndsWith(BaseSuffix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, ExchangeRateColumn, StringComparison.OrdinalIgnoreCase);
    }
}
