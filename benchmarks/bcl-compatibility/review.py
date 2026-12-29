"""Run from a Release build of FScript. All file operations use a temporary directory."""
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from concurrent.futures import ThreadPoolExecutor
from collections import Counter
import os
import sys
import textwrap

CLI = Path(__file__).resolve().parents[2] / "src/FScript/bin/Release/net11.0/fscript.dll"
IMPORTS = """import dotnet::System as Bcl
import dotnet::System.IO as IO
import dotnet::System.Linq as Linq
import dotnet::System.Text as Text
import dotnet::System.Text.RegularExpressions as Rx
import dotnet::System.Text.Json as Json
import dotnet::System.Net.Http as Http
import dotnet::System.Diagnostics as D
import dotnet::System.Security.Cryptography as Crypto
import dotnet::System.Globalization as Culture
import dotnet::System.Collections.Generic as Generic
"""

# The final expression must test the result. A third field retries the same task
# with more context. Use a newline between local bindings and the assertion.
GROUPS = {
    "Files": [
        ("Path.Combine", 'IO.Path.GetFileName (IO.Path.Combine ["dir";"item.txt"]) = "item.txt"'),
        ("ReadAllLines", 'IO.File.ReadAllLines "input.txt" = ["red";"blue"]'),
        ("WriteAllText", 'let written = IO.File.WriteAllText "output.txt" "hello"\nIO.File.ReadAllText "output.txt" = "hello"'),
        ("GetFiles", 'List.length (IO.Directory.GetFiles "." "*.txt" IO.SearchOption.TopDirectoryOnly) > 0'),
        ("FileInfo.Length", '(IO.FileInfo "input.txt").Length = 9'),
        ("ReadAllTextAsync", 'let text = IO.File.ReadAllTextAsync "input.txt" |> Task.await\ntext = "red\\nblue\\n"'),
        ("Manual disposal", 'let stream = IO.MemoryStream()\nlet alias = stream\nstream.Dispose()\nalias.CanRead = false'),
        ("Nested disposal", 'let data = IO.MemoryStream()\nlet write () =\n    let writer = IO.StreamWriter data\n    writer.Write "ok"\n    let length = data.Length\n    writer.Dispose()\n    length\nlet size = write()\n(size, data.CanRead, data.ToArray()) = (0, false, [111;107])'),
        ("OpenRead", 'let stream = IO.File.OpenRead "input.txt"\nlet result = stream.Length = 9\nstream.Dispose()\nresult'),
    ],
    "Text": [
        ("String.Join", 'Bcl.String.Join "-" ["a";"b"] = "a-b"'),
        ("String.Compare", 'Bcl.String.Compare "A" "a" Bcl.StringComparison.OrdinalIgnoreCase = 0'),
        ("String.Trim", 'let text = " a "\ntext.Trim() = "a"'),
        ("String.Split", 'let text = "a,b"\ntext.Split "," Bcl.StringSplitOptions.None = ["a";"b"]',
         'let text = "a,b"\ntext.Split "," (options: Bcl.StringSplitOptions.None) = ["a";"b"]'),
        ("String.ToUpperInvariant", '" hello ".Trim().ToUpperInvariant() = "HELLO"'),
        ("String.Length", '"hello".Length = 5'),
        ("String.Substring", '"hello".Substring 1 3 = "ell"'),
        ("String.StartsWith", '"hello".StartsWith "HE" Bcl.StringComparison.OrdinalIgnoreCase'),
        ("StringBuilder", 'let buffer = Text.StringBuilder "a"\nlet next = buffer.Append "b"\nnext.ToString() = "ab"'),
        ("UTF8.GetBytes", 'Text.Encoding.UTF8.GetBytes "A" = [65]'),
        ("String.Format", 'Bcl.String.Format "number {0}" 42 = "number 42"'),
    ],
    "Math": [
        ("Int64.ToString", 'let n = 42\nn.ToString "X" = "2A"'),
        ("Double.ToString", 'let n = 3.5\nn.ToString "F2" Culture.CultureInfo.InvariantCulture = "3.50"'),
        ("Int64.CompareTo", 'let n = 4294967296\nn.CompareTo 4294967295 = 1'),
        ("Boolean.ToString", 'true.ToString() = "True"'),
        ("Abs", 'Bcl.Math.Abs (-4) = 4'),
        ("Round", 'Bcl.Math.Round 2.5 Bcl.MidpointRounding.AwayFromZero = 3.0'),
        ("Clamp", 'Bcl.Math.Clamp 12 0 10 = 10'),
        ("TryParse", 'Bcl.Int32.TryParse "42" = (true,42)'),
        ("DivRem", 'Bcl.Math.DivRem 17 5 = (3,2)'),
        ("Abs function", 'let abs = Bcl.Math.Abs\nabs (-3) = 3', 'let abs (n: int) = Bcl.Math.Abs n\nabs (-3) = 3'),
        ("BigMul narrow", 'let product: int = Bcl.Math.BigMul 3 4\nproduct = 12'),
    ],
    "Dates": [
        ("DateTime.AddDays", 'let start = Bcl.DateTime 2024 2 28\n(start.AddDays 1.0).Day = 29'),
        ("DayOfWeek", '(Bcl.DateTime 2026 12 25).DayOfWeek = Bcl.DayOfWeek.Friday'),
        ("DateOnly.Deconstruct", '(Bcl.DateOnly 2026 12 25).Deconstruct() = (2026,12,25)'),
        ("TimeOnly.Deconstruct", 'let parts = (Bcl.TimeOnly 14 30).Deconstruct()\nlet (h,m) = parts\nh = 14 && m = 30', 'let (h,m) = (Bcl.TimeOnly 14 30).Deconstruct()\nh = 14 && m = 30'),
        ("TimeSpan.FromHours", '(Bcl.TimeSpan.FromHours 2.0).TotalMinutes = 120.0'),
        ("DateTime.ParseExact", 'let date = Bcl.DateTime.ParseExact "20261225" "yyyyMMdd" Culture.CultureInfo.InvariantCulture\ndate.Year = 2026'),
        ("Unix time", '(Bcl.DateTimeOffset.FromUnixTimeSeconds 0).Year = 1970'),
    ],
    "Collections": [
        ("Range", 'Linq.Enumerable.Range 1 3 = [1;2;3]'),
        ("Sum", 'Linq.Enumerable.Sum [1;2;3] = 6'),
        ("Nullable Max", 'Linq.Enumerable.Max [Some 4;None;Some 2] = Some 4'),
        ("Distinct", 'Linq.Enumerable.Distinct [1;1;2] = [1;2]'),
        ("Reverse", 'Linq.Enumerable.Reverse [1;2] = [2;1]'),
        ("Empty", 'let empty: int list = Linq.Enumerable.Empty()\nList.length empty = 0'),
        ("Repeat", 'Linq.Enumerable.Repeat "a" 2 = ["a";"a"]'),
        ("Concat", 'Linq.Enumerable.Concat [1;2] [3] = [1;2;3]'),
        ("Contains", 'Linq.Enumerable.Contains ["a";"b"] "b"'),
        ("Take", 'Linq.Enumerable.Take [1;2;3] 2 = [1;2]'),
        ("Skip", 'Linq.Enumerable.Skip [1;2;3] 1 = [2;3]'),
        ("SequenceEqual", 'Linq.Enumerable.SequenceEqual [1;2] [1;2]'),
        ("Select", 'Linq.Enumerable.Select [1;2] (fun n -> n + 1) = [2;3]'),
        ("Where", 'Linq.Enumerable.Where [1;2;3] (fun n -> n > 1) = [2;3]'),
        ("Any", 'Linq.Enumerable.Any [1;2] (fun n -> n = 2)'),
        ("All", 'Linq.Enumerable.All [1;2] (fun n -> n > 0)'),
        ("Count", 'Linq.Enumerable.Count [1;2] (fun n -> n = 2) = 1'),
        ("Aggregate", 'Linq.Enumerable.Aggregate [1;2] 10 (fun a b -> a + b) = 13'),
        ("OrderBy", 'Linq.Enumerable.OrderBy ["aa";"b"] String.length = ["b";"aa"]'),
        ("Array.Exists", 'Bcl.Array.Exists [1;2] (fun n -> n = 1)'),
        ("Dictionary", 'let dict = Generic.Dictionary<string,int>()\ndict.Count = 0',
         'let dict = Generic.Dictionary<string,int>()\nMap.count dict = 0'),
        ("ToDictionary", 'let bySize = Linq.Enumerable.ToDictionary ["bb";"a"] String.length\nMap.values bySize = ["a";"bb"]'),
        ("Dictionary copy", 'let copy = Generic.Dictionary<string,int> { ["x"] = 42 }\ncopy["x"] = Some 42'),
        ("GetValueOrDefault", 'Generic.CollectionExtensions.GetValueOrDefault { ["x"] = 1 } "y" 42 = 42'),
        ("TryAdd", 'let items = { ["x"] = 1 }\nlet added = Generic.CollectionExtensions.TryAdd items "y" 2\nadded && Map.count items = 1'),
        ("Remove", 'let (ok, value) = Generic.CollectionExtensions.Remove { [1] = "one" } 2\n(ok, value) = (false, None)'),
        ("ReadOnlyDictionary", 'let items = Generic.CollectionExtensions.AsReadOnly { [true] = 1; [false] = 2 }\nMap.values items = [2;1]'),
        ("ReadOnlyCollection", 'Generic.CollectionExtensions.AsReadOnly [3;2;1] = [3;2;1]'),
    ],
    "Regex": [
        ("IsMatch", 'Rx.Regex.IsMatch "Ab" "^ab$" Rx.RegexOptions.IgnoreCase'),
        ("Replace", 'Rx.Regex.Replace "a:b" ":" "-" = "a-b"'),
        ("Split", 'Rx.Regex.Split "a,b" "," = ["a";"b"]'),
        ("Match.Value", '(Rx.Regex.Match "x42" "[0-9]+").Value = "42"'),
        ("Matches.Count", '(Rx.Regex.Matches "ab" ".").Count = 2',
         'List.length (Rx.Regex.Matches "ab" ".") = 2'),
        ("Matches.Value", 'let items = Rx.Regex.Matches "x1y2" "[0-9]"\nList.map (fun m -> m.Value) items = ["1";"2"]'),
        ("Replace callback", 'Rx.Regex.Replace "ab" "." (fun m -> "x") = "xx"'),
        ("Flag options", 'let opts = Rx.RegexOptions.IgnoreCase ||| Rx.RegexOptions.Multiline\n(Rx.Regex "ab" opts).Options.has Rx.RegexOptions.IgnoreCase'),
    ],
    "URI": [
        ("Uri.Host", '(Bcl.Uri "https://example.com/a").Host = "example.com"'),
        ("TryCreate", 'let (ok,value) = Bcl.Uri.TryCreate "https://example.com" Bcl.UriKind.Absolute\nok && Option.isSome value'),
        ("EscapeDataString", 'Bcl.Uri.EscapeDataString "a b" = "a%20b"'),
        ("UriBuilder", 'let b = Bcl.UriBuilder "https://example.com"\nlet changed = { b with Port = 8080 }\nchanged.Uri.Port = 8080'),
        ("Relative URI", 'let root = Bcl.Uri "https://example.com/"\n(root.MakeRelativeUri (Bcl.Uri "https://example.com/a")).ToString() = "a"'),
    ],
    "JSON": [
        ("Serialize", 'Json.JsonSerializer.Serialize [1;2] = "[1,2]"'),
        ("Deserialize", 'let values: int list = Json.JsonSerializer.Deserialize "[1,2]"\nvalues = [1;2]'),
        ("JsonDocument.Parse", 'let doc = Json.JsonDocument.Parse "42"\nlet result = doc.RootElement.GetInt32() = 42\ndoc.Dispose()\nresult'),
        ("JsonElement.Parse", 'let value = Json.JsonElement.Parse "42"\nvalue.GetInt32() = 42', 'let value = Json.JsonElement.Parse "42" (options: Json.JsonDocumentOptions())\nvalue.GetInt32() = 42'),
        ("JsonSerializerOptions", 'let options = Json.JsonSerializerOptions()\nlet pretty = { options with WriteIndented = true }\npretty.WriteIndented'),
    ],
    "HTTP": [
        ("HttpMethod.Get", 'Http.HttpMethod.Get.Method = "GET"'),
        ("HttpClient", 'let client = Http.HttpClient()\nlet result = client.Timeout.TotalSeconds > 0.0\nclient.Dispose()\nresult'),
        ("HttpRequestMessage", 'let request = Http.HttpRequestMessage Http.HttpMethod.Get "https://example.com"\nlet result = request.Method.Method = "GET"\nrequest.Dispose()\nresult'),
        ("StringContent", 'let content = Http.StringContent "hello"\nlet result = true\ncontent.Dispose()\nresult'),
    ],
    "Bytes": [
        ("Base64", 'Bcl.Convert.ToBase64String [1;2;3] = "AQID"'),
        ("Hex", 'Bcl.Convert.ToHexString [65;66] = "4142"'),
        ("SHA256.HashData", 'List.length (Crypto.SHA256.HashData [65;66]) = 32'),
        ("RandomNumberGenerator.GetBytes", 'List.length (Crypto.RandomNumberGenerator.GetBytes 8) = 8'),
        ("SHA256.Create", 'let hash = Crypto.SHA256.Create()\nlet result = hash.HashSize = 256\nhash.Dispose()\nresult'),
    ],
    "Process": [
        ("Command line", 'List.length (Bcl.Environment.GetCommandLineArgs()) > 0'),
        ("ProcessId", 'Bcl.Environment.ProcessId > 0'),
        ("Environment variables", 'Bcl.Environment.GetEnvironmentVariable "FSCRIPT_BCL_PROBE" = Some "ok"'),
        ("Environment dictionary", 'let variables = Bcl.Environment.GetEnvironmentVariables()\nvariables.Count > 0',
         'let variables = Bcl.Environment.GetEnvironmentVariables()\nvariables["FSCRIPT_BCL_PROBE"] = Some "ok"'),
        ("StartInfo", 'let info = D.ProcessStartInfo "demo"\nlet updated = { info with UseShellExecute = false }\nupdated.FileName = "demo"'),
        ("Current process", 'let proc = D.Process.GetCurrentProcess()\nlet result = proc.Id > 0\nproc.Dispose()\nresult'),
    ],
}

def script(cases):
    parts = [IMPORTS]
    names = []
    for i, body in enumerate(cases):
        names.append(f"probe{i}()")
        parts.append(f"let probe{i} () =\n" + textwrap.indent(body, "    "))
    return "\n".join(parts + ["[" + "; ".join(names) + "]\n"])


def execute(directory, *args):
    result = run(["dotnet", *args], cwd=directory, text=True, capture_output=True,
                 env={**os.environ, "FSCRIPT_BCL_PROBE": "ok"}, timeout=180)
    return result.returncode, result.stdout.strip(), result.stderr.strip()


def probe(case):
    (group, name), variants = case
    with TemporaryDirectory() as tmp:
        directory = Path(tmp)
        (directory / "input.txt").write_bytes(b"red\nblue\n")
        errors = []
        for body in variants:
            (directory / "main.fss").write_text(script([body]))
            code, out, err = execute(directory, CLI, "--permissions", "Native,Threading", "main.fss")
            if code == 0 and out == "[true]":
                return group, name, body, errors
            if code == 0 or "Type error" not in err:
                raise RuntimeError(f"{group}/{name} unexpected result: {out} {err}")
            errors.append(err.split("): ", 1)[-1])
        return group, name, None, errors


def main():
    cases = [((group, name), bodies) for group, rows in GROUPS.items() for name, *bodies in rows]
    with ThreadPoolExecutor(max_workers=4) as pool:
        results = list(pool.map(probe, cases))
    passed = []
    counts = Counter()
    for group, name, body, errors in results:
        status = "blocked" if body is None else "retry" if errors else "direct"
        counts[status] += 1
        print(group, name, status, " / ".join(e.splitlines()[0][:230] for e in errors), sep="\t")
        if body:
            passed.append(body)
    print(dict(counts), flush=True)
    # Alternative BCL calls are useful workarounds, outside the primary score.
    alternatives = [
        ("Chunk", 'Linq.Enumerable.Chunk [3;1;2] 2 = [[3;1];[2]]'),
        ("SelectMany nested lists", 'Linq.Enumerable.SelectMany [[3;1];[];[2]] (fun row -> row) = [3;1;2]'),
        ("List of maps", 'let copies = Linq.Enumerable.Repeat { ["b"] = 2; ["a"] = 1 } 2\nList.map Map.keys copies = [["a";"b"];["a";"b"]]'),
        ("Map of lists", 'let rows = Generic.Dictionary<string,int list> { ["a"] = [1;2] }\nGeneric.CollectionExtensions.GetValueOrDefault rows "a" [] = [1;2]'),
        ("Map of maps", 'let table = Generic.Dictionary<string,int map> { ["a"] = { ["z"] = 2 } }\nMap.values table = [{ ["z"] = 2 }]'),
        ("Async file round trip", 'let written = IO.File.WriteAllTextAsync "async.txt" "hello" |> Task.await\n(IO.File.ReadAllLinesAsync "async.txt" |> Task.await) = ["hello"]'),
        ("Async content", 'let content = Http.StringContent "hello"\nlet text = content.ReadAsStringAsync() |> Task.continueWith String.length\nlet result = Task.awaitAll [text; Task.fromResult 2] = [5;2]\ncontent.Dispose()\nresult'),
        ("Async nullable result", 'let reader = IO.StringReader ""\nlet result = (reader.ReadLineAsync() |> Task.await) = None\nreader.Dispose()\nresult'),
        ("Encoding via concrete constructor", '(Text.UTF8Encoding()).GetBytes "A" = [65]'),
        ("Count without MatchCollection", 'Rx.Regex.Count "ab" "." = 2'),
    ]
    for name, body in alternatives:
        _, _, solution, errors = probe((("Alternative", name), [body]))
        print(name, errors or "passed", flush=True)
        if solution:
            passed.append(solution)
    if not passed:
        sys.exit("No successes to verify")
    with TemporaryDirectory() as tmp:
        directory = Path(tmp)
        (directory / "input.txt").write_bytes(b"red\nblue\n")
        (directory / "matrix.fss").write_text(script(passed))
        expected = "[" + ";".join(["true"] * len(passed)) + "]"

        def check(label, *args, compare=False):
            code, out, err = execute(directory, *args)
            if code or (compare and out != expected):
                sys.exit(f"{label} failed\n{out}\n{err}")
            print(label, "passed", flush=True)

        check("Interpreter", CLI, "--permissions", "Native,Threading", "matrix.fss", compare=True)
        for target in ["ir", "dotnet", "csharp", "aot"]:
            args = ["dotnet", "--aot"] if target == "aot" else [target]
            check("Compile " + target, CLI, "compile", "matrix.fss", "--target", *args, "--output", target)
            if target == "ir":
                runner = Path(__file__).resolve().with_name("execute-ir.fsx")
                check("Executable LIR", "fsi", "--lib:" + str(CLI.parent), runner, compare=True)
            elif target == "dotnet":
                check("IL", "dotnet/matrix.dll", compare=True)
            elif target == "csharp":
                check("Build C#", "build", "csharp/Program.csproj", "-c", "Release", "-o", "cs-bin")
                check("C#", "cs-bin/Program.dll", compare=True)
            elif target == "aot":
                binary = directory / "aot" / ("matrix.exe" if os.name == "nt" else "matrix")
                result = run([binary], cwd=directory, text=True, capture_output=True,
                             env={**os.environ, "FSCRIPT_BCL_PROBE": "ok"}, timeout=60)
                if result.returncode or result.stdout.strip() != expected:
                    sys.exit(f"AOT failed\n{result.stdout}\n{result.stderr}")
                print("Native AOT passed")


if __name__ == "__main__":
    main()
