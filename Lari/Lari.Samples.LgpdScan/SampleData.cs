using System.Text;
using System.Text.Json;
using Lari.Samples.Common;

namespace Lari.Samples.LgpdScan;

/// <summary>
/// Writes the synthetic documents of <c>data/documents</c> (run once with <c>--write-sample-data</c> and committed). Nothing here can belong
/// to a real person: names are fictional, e-mail addresses are on reserved domains (example.com, example.org, example.test), CPF and CNPJ
/// numbers are patterned with deliberately wrong check digits, phone and RG numbers use zeros or ascending digits, the address is on a
/// fictional street with CEP 00000-000, and the secret-shaped strings carry the prefix <c>lari_demo_</c> and zeros.
/// </summary>
public static class SampleData
{
    /// <summary>The text of the image that only OCR can read (offline it is registered for the image's SHA-256).</summary>
    public const string OcrText =
        "Visitor card (synthetic example)\nName: Lucia Amostra\nCPF: 000.111.222-33\nPhone: (31) 90000-1111";

    /// <summary>Writes every file under <paramref name="dataDirectory"/> (<c>documents</c> folder and <c>ocr-fixtures.json</c>).</summary>
    public static void Write(string dataDirectory)
    {
        var documents = Path.Combine(dataDirectory, "documents");
        Directory.CreateDirectory(documents);
        WriteText(Path.Combine(documents, "customer-record.txt"), CustomerRecord);
        WriteText(Path.Combine(documents, "integration-notes.md"), IntegrationNotes);
        File.WriteAllBytes(Path.Combine(documents, "occupational-health-note.docx"), SampleDocumentFactory.Docx(
        [
            DocxBlock.Heading("Occupational health note (synthetic example)"),
            DocxBlock.Paragraph("The employee Joao Demonstracao reported hypertension and attends monthly follow-up appointments (ICD I10)."),
            DocxBlock.Paragraph("Awareness week: free blood pressure checks and information about diabetes and asthma are offered to all staff.")
        ]));
        File.WriteAllBytes(Path.Combine(documents, "payroll-export.xlsx"), SampleDocumentFactory.Xlsx(
        [
            ("Employees",
            [
                ["Name", "CPF", "Phone", "E-mail"],
                ["Ana Modelo", "111.222.333-44", "(11) 91234-5678", "ana.modelo@example.test"],
                ["Carlos Amostra", "222.333.444-55", "(21) 93456-7890", "carlos.amostra@example.com"]
            ]),
            ("Suppliers",
            [
                ["Name", "CNPJ"],
                ["Exemplo Suprimentos Ltda", "98.765.432/0001-00"]
            ])
        ]));
        File.WriteAllBytes(Path.Combine(documents, "incident-report.pdf"), SampleDocumentFactory.Pdf(
        [
            [
                "# Incident report (synthetic example)",
                string.Empty,
                "Security staff recorded the visitor Pedro Ficticio, RG 23.456.789-0.",
                string.Empty,
                "The visitor left the contact e-mail pedro.ficticio@example.com."
            ],
            [
                "# Follow-up",
                string.Empty,
                "The visitor lives at Avenida Exemplo 456, CEP 00000-000.",
                string.Empty,
                "He asked to be called on +55 21 90000-0000."
            ]
        ]));
        var image = SampleDocumentFactory.Png("scan-attachment");
        File.WriteAllBytes(
            Path.Combine(documents, "scan-attachment.docx"),
            SampleDocumentFactory.Docx([DocxBlock.Paragraph("Scanned attachment, image only.")], [image]));
        File.WriteAllText(
            Path.Combine(dataDirectory, "ocr-fixtures.json"),
            JsonSerializer.Serialize(new Dictionary<string, string> { [FakeOcrService.Hash(image)] = OcrText }, new JsonSerializerOptions { WriteIndented = true }) + "\n",
            new UTF8Encoding(false));
    }

    private static void WriteText(string path, string text)
        => File.WriteAllText(path, text.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));

    private const string CustomerRecord = """
        Customer onboarding record (synthetic example)

        Customer: Maria Exemplo
        CPF: 123.456.789-00
        RG: 12.345.678-9
        E-mail: maria.exemplo@example.com
        Phone: +55 11 91234-5678
        Address: Rua Ficticia 123, Bairro Demo, Cidade Exemplo - EX, CEP 00000-000

        Note for the support team: a Brazilian CPF is written as 000.000.000-00, with a dot after every third digit.

        Order reference ORD 00000000001 was created on the same day.
        """;

    private const string IntegrationNotes = """
        # Integration notes (synthetic example)

        ## Supplier

        Supplier: Exemplo Fornecedora Ltda, CNPJ 12.345.678/0001-00.

        Contact: contato@example.org

        ## Deployment

        The service reads its settings from the environment. A developer left this in a script:

        // owner: build-bot@example.org
        Authorization: Bearer lari_demo_token_0000000000000000

        The database connection string is Server=db.example.test;User Id=demo;Password=lari_demo_key_0000000000000000;

        Version 1.2.3.4-5 of the importer is installed.
        """;
}
