using System.Text.Json.Nodes;
using NUnit.Framework;

namespace FScript.LanguageServer.Tests;

[TestFixture]
public sealed class ExportAttributeTests
{
    private static void WithDocument(string source, Action<LspClient.Client, string, JsonNode> test)
    {
        var client = LspClient.StartCSharp();
        var path = Path.Combine(Path.GetTempPath(), $"exports-{Guid.NewGuid():N}.fss");
        File.WriteAllText(path, source);
        var uri = new Uri(path).AbsoluteUri;
        try
        {
            LspTestFixture.Initialize(client);
            LspClient.SendNotification(client, "textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "fscript", ["version"] = 1, ["text"] = source }
            });
            var diagnostics = LspClient.ReadUntil(client, 10_000, msg => msg["method"]?.GetValue<string>() == "textDocument/publishDiagnostics" && msg["params"]?["uri"]?.GetValue<string>() == uri);
            test(client, uri, diagnostics);
        }
        finally
        {
            try { LspTestFixture.Shutdown(client); } catch { }
            LspClient.Stop(client);
            File.Delete(path);
        }
    }

    private static JsonNode Request(LspClient.Client client, string uri, string method, int line, int character)
    {
        LspClient.SendRequest(client, 751, method, new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
            ["context"] = new JsonObject { ["includeDeclaration"] = true }
        });
        return LspClient.ReadUntil(client, 10_000, msg => msg["id"] is JsonValue value && value.TryGetValue<int>(out var id) && id == 751);
    }

    [Test]
    public void Multiline_export_attributes_preserve_symbols_hover_and_constructor_references()
    {
        WithDocument("type Flag = Default | Dispatch\n[<export([Default])>]\nlet defaults (context: int) = context\ndefaults 42", (client, uri, diagnostics) =>
        {
            Assert.That(diagnostics["params"]?["diagnostics"]?.AsArray().Count, Is.Zero);
            var attributeHover = Request(client, uri, "textDocument/hover", 1, 4);
            Assert.That(attributeHover["result"]?["contents"]?["value"]?.GetValue<string>(), Does.Contain("static metadata"));
            var constructorHover = Request(client, uri, "textDocument/hover", 1, 12);
            Assert.That(constructorHover["result"]?["contents"]?["value"]?.GetValue<string>(), Does.Contain("Flag"));
            var references = Request(client, uri, "textDocument/references", 1, 12);
            Assert.That(references["result"]?.AsArray().Count, Is.GreaterThanOrEqualTo(2));
            var definition = Request(client, uri, "textDocument/definition", 1, 12);
            Assert.That(definition["result"], Is.Not.Null);
            var bodyHover = Request(client, uri, "textDocument/hover", 2, 31);
            Assert.That(bodyHover["result"]?["contents"]?["value"]?.GetValue<string>(), Does.Contain("int"));
        });
    }

    [Test]
    public void Incomplete_metadata_completion_preserves_constructors_and_omits_functions()
    {
        WithDocument("type Flag = Default | Dispatch\nlet Danger x = x\n[<export([D", (client, uri, _) =>
        {
            var completion = Request(client, uri, "textDocument/completion", 2, 11);
            var labels = completion["result"]?["items"]?.AsArray().Select(item => item?["label"]?.GetValue<string>()).ToArray();
            Assert.That(labels, Does.Contain("Default"));
            Assert.That(labels, Does.Contain("Dispatch"));
            Assert.That(labels, Does.Not.Contain("Danger"));
        });
    }

    [Test]
    public void Attribute_name_completion_offers_export()
    {
        WithDocument("[<ex", (client, uri, _) =>
        {
            var completion = Request(client, uri, "textDocument/completion", 0, 4);
            Assert.That(completion["result"]?["items"]?.AsArray().Select(item => item?["label"]?.GetValue<string>()), Does.Contain("export"));
        });
    }

    [TestCase("[<export([1; true])>]\nlet run x = x", "type")]
    [TestCase("[<export(getFlags ())>]\nlet run x = x", "parse")]
    public void Invalid_metadata_reports_editor_diagnostics(string source, string phase)
    {
        WithDocument(source, (_, _, diagnostics) =>
        {
            var items = diagnostics["params"]?["diagnostics"]?.AsArray();
            Assert.That(items?.Count, Is.GreaterThan(0));
            Assert.That(items?.Any(item => item?["source"]?.GetValue<string>()?.Contains(phase) == true || item?["code"]?.ToString().Contains(phase) == true), Is.True);
        });
    }
}
