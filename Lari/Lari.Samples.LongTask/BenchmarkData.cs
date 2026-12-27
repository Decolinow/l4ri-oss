using System.ComponentModel;
using System.Globalization;
using System.Text;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.Samples.LongTask;

/// <summary>
/// The synthetic data the benchmark goals name (documents, records, contracts, accounts) and the facts a correct answer has to
/// mention. Everything is generated here, so two runs read the same files.
/// </summary>
public static class BenchmarkData
{
    /// <summary>The files, by name.</summary>
    public static IReadOnlyDictionary<string, string> Files { get; } = Build();

    /// <summary>The identifiers a deliverable of a case has to mention, and how many of them at least.</summary>
    public static IReadOnlyDictionary<string, (IReadOnlyList<string> Ids, int Minimum)> Facts { get; } =
        new Dictionary<string, (IReadOnlyList<string>, int)>(StringComparer.Ordinal)
        {
            ["month-close"] = (["B-05", "B-09"], 2),
            ["crm-duplicates"] = (["P-03", "P-17", "P-08", "P-22", "P-11", "P-29"], 6),
            ["report-20-documents"] = (Ids("DOC-", 20), 20),
            ["contract-review"] = (Ids("CT-", 15), 15),
            ["record-migration"] = (["R-07", "R-19", "R-33", "R-44"], 4),
            ["trend-research"] = (Ids("SRC-", 12), 10)
        };

    private static string[] Ids(string prefix, int count)
        => Enumerable.Range(1, count).Select(i => prefix + i.ToString("00", CultureInfo.InvariantCulture)).ToArray();

    private static Dictionary<string, string> Build()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["brand/guide.md"] = "Brand: Serra Coffee. Voice: warm, plain, no superlatives. Every post has exactly one message and one "
                + "call to action, at most 80 words, and never promises health benefits. Next week is Monday to Friday.",
            ["product/facts.md"] = "Serra Coffee: arabica grown at 1200 m, roasted every Tuesday, sold in 250 g bags, ships in two days, "
                + "subscription with a free grinder after three months. The one minute video is for first-time buyers."
        };

        var bank = new StringBuilder("line,date,description,amount\n");
        var ledger = new StringBuilder("line,date,description,amount\n");
        for (var i = 1; i <= 12; i++)
        {
            var id = "B-" + i.ToString("00", CultureInfo.InvariantCulture);
            var amount = i == 5 ? 320 : i == 9 ? 401 : 100 + 37 * i;
            var row = string.Create(CultureInfo.InvariantCulture, $"{id},2026-11-{i * 2:00},Payment {i},");
            bank.AppendLine(row + amount.ToString("0.00", CultureInfo.InvariantCulture));
            if (i != 5) ledger.AppendLine(row + (i == 9 ? 410 : amount).ToString("0.00", CultureInfo.InvariantCulture));
        }

        files["finance/bank-statement.csv"] = bank.ToString();
        files["finance/ledger.csv"] = ledger.ToString();

        var copies = new Dictionary<int, int> { [17] = 3, [22] = 8, [29] = 11 };
        var contacts = new StringBuilder("id,name,email,phone\n");
        for (var i = 1; i <= 30; i++)
        {
            var same = copies.GetValueOrDefault(i, i);
            var name = copies.ContainsKey(i) ? $"CONTACT {same} " : $"Contact {same}";
            contacts.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"P-{i:00},{name},contact{same}@example.test,+55 11 90000-{same:0000}"));
        }

        files["crm/contacts.csv"] = contacts.ToString();

        string[] topics = ["billing", "onboarding", "search", "mobile app", "support"];
        for (var i = 1; i <= 20; i++)
        {
            var topic = topics[i % topics.Length];
            files[string.Create(CultureInfo.InvariantCulture, $"project/DOC-{i:00}.md")] = string.Create(CultureInfo.InvariantCulture,
                $"DOC-{i:00} ({topic}). Decision: change step {i} of {topic} next sprint. Risk: the change depends on vendor {i % 4 + 1}. Open point: who owns test {i}?");
        }

        for (var i = 1; i <= 12; i++)
        {
            files[string.Create(CultureInfo.InvariantCulture, $"market/SRC-{i:00}.md")] = string.Create(CultureInfo.InvariantCulture,
                $"SRC-{i:00}, industry note, quarter Q4 2026. {Trend(i)} grew {5 + i} percent among specialty coffee buyers.");
        }

        for (var i = 1; i <= 15; i++)
        {
            var penalty = i % 5 == 0 ? "There is no penalty." : string.Create(CultureInfo.InvariantCulture, $"Penalty: {i} monthly fees.");
            var risky = i % 4 == 0 ? " The supplier may change prices at any time without notice." : string.Empty;
            files[string.Create(CultureInfo.InvariantCulture, $"contracts/CT-{i:00}.md")] = string.Create(CultureInfo.InvariantCulture,
                $"Contract CT-{i:00} with Supplier {i}. Renews on 2027-{i % 12 + 1:00}-15 unless cancelled 60 days before. {penalty}{risky}");
        }

        var records = new StringBuilder("id;name;email;since\n");
        for (var i = 1; i <= 50; i++)
        {
            var id = string.Create(CultureInfo.InvariantCulture, $"R-{i:00}");
            var email = i == 7 ? string.Empty : $"r{i}@example.test";
            var since = i == 19 ? "31/02/2025" : string.Create(CultureInfo.InvariantCulture, $"{i % 27 + 1:00}/03/2025");
            var name = i == 33 ? string.Empty : $"Customer {i}";
            records.AppendLine($"{id};{(i == 44 ? "Customer 12" : name)};{(i == 44 ? "r12@example.test" : email)};{since}");
        }

        files["migration/records.csv"] = records.ToString();
        files["migration/format.md"] = "New format: JSON with id, name (required), email (required), since (ISO date, a real calendar day). "
            + "A record with the same email as an earlier one is a duplicate and is not migrated. Rejected records keep their id and a reason.";
        return files;
    }

    private static string Trend(int i) => (i % 4) switch
    {
        0 => "Cold brew at home",
        1 => "Subscription delivery",
        2 => "Origin traceability",
        _ => "Lighter roasts"
    };
}

/// <summary>The files of one case: what the agents read and what they delivered. A new one for every case and arm.</summary>
public sealed class BenchmarkWorkspace
{
    private readonly object _gate = new();
    private readonly SortedDictionary<string, string> _deliverables = new(StringComparer.Ordinal);

    /// <summary>What was delivered, by name.</summary>
    public IReadOnlyDictionary<string, string> Deliverables
    {
        get
        {
            lock (_gate)
            {
                return new SortedDictionary<string, string>(_deliverables, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Lists the data files.</summary>
    [Description("Lists the names of the data files.")]
    [LariTool("list_data", Risk = ToolRisk.ReadOnly)]
    public string ListData() => string.Join('\n', BenchmarkData.Files.Keys.Order(StringComparer.Ordinal));

    /// <summary>Reads one data file.</summary>
    [Description("Reads one data file by the name list_data returns.")]
    [LariTool("read_data", Risk = ToolRisk.ReadOnly)]
    public string ReadData(string name)
        => BenchmarkData.Files.TryGetValue(name, out var content) ? content : $"There is no file '{name}'.";

    /// <summary>Delivers a finished file.</summary>
    [Description("Saves a finished deliverable (report, posts, script, captions) under a name.")]
    [LariTool("save_deliverable", Risk = ToolRisk.Write)]
    public string SaveDeliverable(string name, string content)
    {
        lock (_gate)
        {
            _deliverables[name] = content;
        }

        return $"Saved {name}.";
    }

    /// <summary>A stand-in for speech generation: it records the text the narration file would speak.</summary>
    [Description("Generates the narration audio of a text. Returns the name of the audio file.")]
    [LariTool("create_narration", Risk = ToolRisk.Write)]
    public string CreateNarration(string text)
    {
        lock (_gate)
        {
            _deliverables["narration.wav"] = "(synthetic audio that speaks) " + text;
        }

        return "narration.wav";
    }
}
