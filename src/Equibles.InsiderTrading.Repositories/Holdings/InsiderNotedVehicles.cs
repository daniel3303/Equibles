namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Tells apart the vehicles of one person whose rows only point at a footnote. "See footnote" on two
/// rows is no sign that they report one vehicle, so a row follows an earlier one only when the notes
/// state the same holder or read the same, when its balance runs on from the other's, or when one
/// note is mostly the other reworded.
/// </summary>
internal static class InsiderNotedVehicles
{
    // Half of all the words two notes use are shared: a plan or account described again in other
    // words passes, and another vehicle of the same person, which states its own holder, never asks.
    private const double Reworded = 0.5;

    /// <summary>
    /// Names the vehicle of every such balance, and leaves out one that a later trade of the same
    /// filing and vehicle starts from.
    /// </summary>
    public static List<InsiderHoldingBalance> Assign(List<InsiderHoldingBalance> balances)
    {
        var passed = new HashSet<InsiderHoldingBalance>();
        var persons = balances
            .Where(balance =>
                !balance.IsDirect
                && balance.Holder == null
                && InsiderHolderNames.PointsAtNotes(balance.Vehicle)
            )
            .GroupBy(balance => (balance.Owner, balance.ShareClass));
        foreach (var person in persons)
        {
            var shortNames = InsiderNotedHolders.ShortNames(
                person.SelectMany(balance => balance.Notes).Distinct()
            );
            var vehicles = new List<Vehicle>();
            var filings = person
                .OrderBy(balance => balance.Filing)
                .ThenBy(balance => balance.Closing.TransactionOrder)
                .Select(balance => new Row(balance))
                .GroupBy(row => row.Balance.Filing)
                .Select(filing => filing.ToList());
            foreach (var rows in filings)
            {
                Follow(rows, vehicles, shortNames);
                foreach (var vehicle in vehicles)
                    passed.UnionWith(vehicle.Close());
            }
        }
        return passed.Count == 0
            ? balances
            : balances.Where(balance => !passed.Contains(balance)).ToList();
    }

    private static void Follow(
        List<Row> rows,
        List<Vehicle> vehicles,
        ILookup<string, string> shortNames
    )
    {
        var earlier = vehicles.ToList();
        // What the notes state goes first, for any number of rows; the rest take what is left.
        var open = rows.Where(row =>
                !Joins(row, earlier.FindLast(vehicle => vehicle.Names(row, shortNames)))
            )
            .ToList();
        open = open.Where(row => !Joins(row, earlier.FindLast(vehicle => vehicle.RunsInto(row))))
            .ToList();
        open = open.Where(row => !Joins(row, Nearest(row, earlier))).ToList();
        foreach (var row in open)
        {
            var found =
                vehicles.Find(vehicle => vehicle.RunsIntoBelow(row))
                ?? vehicles
                    .Skip(earlier.Count)
                    .FirstOrDefault(vehicle => vehicle.Names(row, shortNames));
            if (found == null)
                vehicles.Add(found = new Vehicle($"#{vehicles.Count}"));
            found.Add(row);
        }
    }

    private static bool Joins(Row row, Vehicle vehicle)
    {
        vehicle?.Add(row);
        return vehicle != null;
    }

    private static Vehicle Nearest(Row row, List<Vehicle> vehicles) =>
        vehicles
            .Where(vehicle => !vehicle.IsTaken && !vehicle.StatesOtherThan(row))
            .Select(vehicle => (Vehicle: vehicle, Likeness: vehicle.Likeness(row)))
            .Where(candidate => candidate.Likeness >= Reworded)
            .Reverse()
            .DefaultIfEmpty()
            .MaxBy(candidate => candidate.Likeness)
            .Vehicle;

    private sealed class Row
    {
        public Row(InsiderHoldingBalance balance)
        {
            Balance = balance;
            Holders = InsiderNotedHolders.Stated(balance.Notes);
            // Counts change from filing to filing; "Trust 2" and "2012 Trust" stay.
            Text = string.Join(' ', balance.Notes.SelectMany(Words));
            Vocabulary = balance
                .Notes.SelectMany(note => Words(InsiderNoteText.WithoutAliases(note)))
                .ToHashSet();
        }

        public InsiderHoldingBalance Balance { get; }
        public HashSet<string> Holders { get; }
        public string Text { get; }
        public HashSet<string> Vocabulary { get; }

        private static IEnumerable<string> Words(string note) =>
            InsiderHolderNames
                .Normalize(note)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(word => !IsCount(word));

        private static bool IsCount(string word) =>
            word.Length > 3
            && word.All(char.IsAsciiDigit)
            && !(word.Length == 4 && int.Parse(word) is >= 1900 and <= 2100);
    }

    // One vehicle as its last filing described it, and the rows of the filing being read.
    private sealed class Vehicle(string name)
    {
        private readonly List<Row> _rows = [];
        private HashSet<string> _holders = [];
        private List<Row> _last = [];
        private string _text = "";
        private HashSet<string> _vocabulary = [];

        public bool IsTaken => _rows.Count > 0;

        public void Add(Row row)
        {
            _rows.Add(row);
            if (_last.Count == 0 && _rows.Count == 1)
                Describe(row);
        }

        // Two stated holders decide; where one note states none, only the very same note does.
        public bool Names(Row row, ILookup<string, string> shortNames) =>
            _holders.Count > 0 && row.Holders.Count > 0
                ? _holders.Any(mine =>
                    row.Holders.Any(theirs => InsiderNotedHolders.AreOne(mine, theirs, shortNames))
                )
                : _text.Length > 0 && _text == row.Text;

        public bool StatesOtherThan(Row row) => _holders.Count > 0 && row.Holders.Count > 0;

        // A trade starts from a balance the vehicle closed at, or a holding restates it untouched.
        public bool RunsInto(Row row) =>
            (row.Balance.Opening is > 0 || (!IsTaken && row.Balance.Opening == null))
            && _last.Exists(last =>
                last.Balance.Shares > 0
                && InsiderHoldings.Agrees(
                    row.Balance.Opening ?? row.Balance.Shares,
                    last.Balance.Shares
                )
            );

        public bool RunsIntoBelow(Row row) => _rows.Exists(above => IsNext(above, row));

        public double Likeness(Row row) =>
            (double)_vocabulary.Intersect(row.Vocabulary).Count()
            / Math.Max(1, _vocabulary.Union(row.Vocabulary).Count());

        /// <summary>Ends a filing; returns its balances that a later row of it replaced.</summary>
        public List<InsiderHoldingBalance> Close()
        {
            if (_rows.Count == 0)
                return [];
            var replaced = _rows
                .Where(row => _rows.Exists(below => IsNext(row, below)))
                .Select(row => row.Balance)
                .ToList();
            _rows.ForEach(row => row.Balance.NotedVehicle = name);
            Describe(_rows[^1]);
            _last = [.. _rows];
            _rows.Clear();
            return replaced;
        }

        private void Describe(Row row)
        {
            _holders = row.Holders.Count > 0 ? row.Holders : _holders;
            _text = row.Text.Length > 0 ? row.Text : _text;
            _vocabulary = row.Vocabulary.Count > 0 ? row.Vocabulary : _vocabulary;
        }

        private static bool IsNext(Row above, Row below) =>
            below.Balance.Opening is > 0 and var opening
            && below.Balance.Closing.TransactionOrder > above.Balance.Closing.TransactionOrder
            && InsiderHoldings.Agrees(opening, above.Balance.Shares);
    }
}
