namespace FScript.Cli.Tests

open System
open System.Diagnostics
open System.IO
open System.Text.RegularExpressions
open FScript.Runtime
open FScript.Cli.Tests.Fixtures.Valid
open FScript.Cli.Tests.Fixtures.Conflict
open FScript.Cli.Tests.Fixtures.Invalid
open NUnit.Framework

type private PermissionDirectory(prefix: string) =
    let directory = Directory.CreateTempSubdirectory(prefix)
    member _.FullName = directory.FullName
    interface IDisposable with
        member _.Dispose() = directory.Delete(true)

[<TestFixture>]
type CliTests() =
    let findRepoRoot () =
        let rec loop (dir: string) =
            let sln = Path.Combine(dir, "FScript.sln")
            if File.Exists(sln) then dir
            else
                let parent: DirectoryInfo | null = Directory.GetParent(dir)
                match parent with
                | null -> failwith "Could not locate repository root from test directory"
                | p -> loop p.FullName

        loop TestContext.CurrentContext.TestDirectory

    let runCliRaw (repoRoot: string) (workingDir: string) (args: string list) (stdinText: string option) =
        let projectPath = Path.Combine(repoRoot, "src", "FScript")
        let allArgs = [ "run"; "--project"; projectPath; "-c"; "Release"; "--no-build"; "--" ] @ args

        let psi = ProcessStartInfo()
        psi.FileName <- "dotnet"
        psi.WorkingDirectory <- workingDir
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.RedirectStandardInput <- stdinText.IsSome
        psi.UseShellExecute <- false

        for a in allArgs do
            psi.ArgumentList.Add(a)

        use proc = new Process()
        proc.StartInfo <- psi
        proc.Start() |> ignore

        match stdinText with
        | Some text ->
            proc.StandardInput.Write(text)
            proc.StandardInput.Close()
        | None -> ()

        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        proc.WaitForExit()

        proc.ExitCode, stdout, stderr

    // Existing broad integration checks explicitly opt into their historical grants.
    let runCli repo workingDir args stdin =
        let granted =
            match args with
            | ["--debug-capabilities"] | ["version"] -> args
            | "compile" :: _ -> args
            | "analyze" :: rest -> "analyze" :: "--permissions" :: "All" :: rest
            | _ -> "--permissions" :: "All" :: args
        runCliRaw repo workingDir granted stdin

    let compiledOutput (dir:string) script target output =
        let code,_,error = runCli (findRepoRoot()) dir ["compile";script;"--target";target;"--output";output] None
        Assert.That(code,Is.Zero,error)
        let start = ProcessStartInfo("dotnet",WorkingDirectory=dir,RedirectStandardOutput=true,RedirectStandardError=true)
        let args = if target = "dotnet" then [Path.Combine(output,"main.dll")] else ["run";"--project";output;"-c";"Release"]
        for arg in args do start.ArgumentList.Add(arg)
        use proc = new Process(StartInfo=start)
        proc.Start() |> ignore
        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        proc.WaitForExit()
        Assert.That(proc.ExitCode,Is.Zero,stdout+stderr)
        stdout

    let validProviderAssemblyPath () =
        typeof<ValidExternProvider>.Assembly.Location

    let conflictProviderAssemblyPath () =
        typeof<ConflictExternProvider>.Assembly.Location

    let invalidProviderAssemblyPath () =
        typeof<InvalidExternProvider>.Assembly.Location

    let basicSampleScriptPath (repoRoot: string) =
        Path.Combine(repoRoot, "samples", "basic", "basic.fss")

    let basicSampleDirectory (repoRoot: string) =
        Path.Combine(repoRoot, "samples", "basic")

    [<Test>]
    member _.``Test command discovers neighboring files and runs named cases independently``() =
        use project = new PermissionDirectory("fscript-test-")
        let folder = Directory.CreateDirectory(Path.Combine(project.FullName, "pricing")).FullName
        File.WriteAllText(Path.Combine(folder, "pricing.fss"), "[<export>] let price = 2.5")
        File.WriteAllLines(Path.Combine(folder, "pricing_test.fss"),
            [ "import \"pricing.fss\" as Pricing"
              ""
              "let register pair ="
              "    match pair with"
              "    | (name, expected) -> Test.case name (fun () -> Assert.near 0.01 expected Pricing.price)"
              ""
              "List.iter register [(\"bad price\", 3.0); (\"good price\", 2.5)]"
              ""
              "Test.case \"structural equality\" (fun () -> Assert.equal (Some [1; 2]) (Some [1; 2]))"
              "Test.case \"different values\" (fun () -> Assert.equal [1; 2] [2; 1])"
              "Test.case \"invalid tolerance\" (fun () -> Assert.near (0.0 - 1.0) 2.5 2.5)" ])
        File.WriteAllText(Path.Combine(project.FullName, "ignored.fss"), "this ordinary script should be ignored")
        let cli args = runCliRaw (findRepoRoot ()) project.FullName ("test" :: "--no-config" :: "--no-default-externs" :: "--permissions" :: "None" :: args) None
        let code, output, error = cli []
        Assert.That(code, Is.EqualTo(1), error)
        Assert.That(output, Does.Contain("good price").And.Contain("structural equality").And.Contain("2 passed, 3 failed"), error)
        Assert.That(error, Does.Contain("bad price").And.Contain("Expected 3, got 2.5 (absolute error 0.5, tolerance 0.01)"))
        Assert.That(error, Does.Contain("Expected [1;2], got [2;1]").And.Contain("finite, nonnegative tolerance"))
        let filteredCode, filteredOutput, filteredError = cli ["--filter"; "good price"]
        Assert.That(filteredCode, Is.Zero, filteredError)
        Assert.That(filteredOutput, Does.Contain("1 passed, 0 failed"))
        let emptyCode, _, emptyError = cli ["--filter"; "missing"]
        Assert.That(emptyCode, Is.EqualTo(1))
        Assert.That(emptyError, Does.Contain("No test cases matched."))

    [<Test>]
    member _.``Test Explorer discovers without execution and runs one exact case with a report``() =
        use project = new PermissionDirectory("fscript-test-explorer-")
        let file = Path.Combine(project.FullName, "explorer_test.fss")
        File.WriteAllLines(file,
            [ "let rows = [(\"first\", 2); (\"second\", 3)]"
              "Test.each \"group\" rows (fun input -> Assert.equal 2 input)"
              "Test.case \"--profile\" (fun () -> ())"
              "let register () = Test.case \"generated\" (fun () -> raise \"case ran\")"
              "register ()" ])
        File.WriteAllLines(Path.Combine(project.FullName, "other_test.fss"),
            [ "Test.case \"--profile\" (fun () -> ())"
              "raise \"other file ran\"" ])
        let cli args = runCliRaw (findRepoRoot ()) project.FullName ("test" :: args) None
        let discovered, json, discoveryError = cli ["--discover"]
        Assert.That(discovered, Is.Zero, discoveryError)
        Assert.That(json, Does.Contain("group / first").And.Contain("other_test.fss").And.Not.Contain("generated"))
        let report = Path.Combine(project.FullName, "report.json")
        let listed, _, listError = cli ["--file"; "explorer_test.fss"; "--list"; "--report"; report]
        Assert.That(listed, Is.Zero, listError)
        Assert.That(File.ReadAllText report, Does.Contain("generated"))
        let passed, output, exactError = cli ["--file"; "explorer_test.fss"; "--case=--profile"; "--report"; report]
        Assert.That(passed, Is.Zero, exactError)
        Assert.That(output, Does.Contain("1 passed, 0 failed").And.Not.Contain("Test profile"))
        let failed, _, failedError = cli ["--file"; "explorer_test.fss"; "--case"; "group / second"; "--report"; report]
        Assert.That(failed, Is.EqualTo(1), failedError)
        use contents = System.Text.Json.JsonDocument.Parse(File.ReadAllText report)
        let result = contents.RootElement[0]
        Assert.That(contents.RootElement.GetArrayLength(), Is.EqualTo(1))
        Assert.That(result.GetProperty("Name").GetString(), Is.EqualTo("group / second"))
        Assert.That(result.GetProperty("Message").GetString(), Is.EqualTo("Expected 2, got 3."))
        Assert.That(result.GetProperty("Input").GetString(), Is.EqualTo("3"))
        Assert.That(result.GetProperty("Line").GetInt32(), Is.EqualTo(2))

    [<Test>]
    member _.``Assertion failures include the exact call location including imported helpers``() =
        use project = new PermissionDirectory("fscript-test-location-")
        File.WriteAllLines(Path.Combine(project.FullName, "checks.fss"),
            [ "[<export>] let check value ="
              "    Assert.equal 0 value" ])
        File.WriteAllLines(Path.Combine(project.FullName, "location_test.fss"),
            [ "import \"checks.fss\" as Checks"
              "Test.each \"helper\" [(\"bad\", 2); (\"good\", 0)] Checks.check"
              "Test.case \"direct\" (fun () ->"
              "    Assert.equal 1 1"
              "    Assert.near 0.0 0.0 1.0)" ])
        let code, output, error = runCliRaw (findRepoRoot ()) project.FullName ["test"; "--no-default-externs"; "--permissions"; "None"] None
        Assert.That(code, Is.EqualTo(1), error)
        Assert.That(output, Does.Contain("helper / good").And.Contain("1 passed, 2 failed"))
        Assert.That(error, Does.Contain("helper / bad").And.Contain("Input: 2").And.Contain("checks.fss:2:5: Expected 0, got 2."))
        Assert.That(error, Does.Contain("location_test.fss:5:5: Expected 0, got 1"))

    [<Test>]
    member _.``Test profiling is opt in and times selected rows and failed setup``() =
        use project = new PermissionDirectory("fscript-test-profile-")
        File.WriteAllLines(Path.Combine(project.FullName, "rows_test.fss"),
            [ "Test.each \"pricing\" [(\"good\", 2); (\"bad\", 3)] (fun value -> Assert.equal 2 value)"
              "Test.case \"unselected\" (fun () -> ())" ])
        File.WriteAllText(Path.Combine(project.FullName, "broken_test.fss"), "let broken =")
        let cli args = runCliRaw (findRepoRoot ()) project.FullName (["test"; "--filter"; "pricing"] @ args) None

        let ordinaryCode, ordinaryOutput, ordinaryError = cli []
        Assert.That(ordinaryCode, Is.EqualTo(1))
        Assert.That(ordinaryOutput, Does.Not.Contain("Test profile"))

        let code, output, error = cli ["--profile"]
        Assert.That(code, Is.EqualTo(ordinaryCode))
        Assert.That(error, Is.EqualTo(ordinaryError))
        Assert.That(output, Does.StartWith(ordinaryOutput))
        let profile = output.Substring(ordinaryOutput.Length)
        Assert.That(profile, Does.Contain("Test profile (wall-clock time)"))
        Assert.That(profile, Does.Contain("File setup (2,").And.Contain("Slowest cases (2,"))
        Assert.That(profile, Does.Match(@"(?m)^    \d+\.\d{3} ms  broken_test\.fss\r?$"))
        Assert.That(profile, Does.Match(@"(?m)^    \d+\.\d{3} ms  rows_test\.fss / pricing / bad\r?$"))
        Assert.That(profile, Does.Contain("rows_test.fss / pricing / good").And.Not.Contain("unselected"))

    [<Test>]
    member _.``Test profiling reports all case totals and limits the ranked list``() =
        use project = new PermissionDirectory("fscript-test-profile-")
        let lines = [ for index in 1 .. 12 -> $"Test.case \"case-{index}\" (fun () -> ())" ]
        File.WriteAllLines(Path.Combine(project.FullName, "many_test.fss"), lines)
        let code, output, error = runCliRaw (findRepoRoot ()) project.FullName ["test"; "--profile"] None
        Assert.That(code, Is.Zero, error)
        Assert.That(output, Does.Contain("12 passed, 0 failed").And.Contain("Slowest cases (12,"))
        let rows = Regex.Matches(output, @"(?m)^    (\d+\.\d{3}) ms  many_test\.fss / case-\d+\r?$")
        Assert.That(rows.Count, Is.EqualTo(10))
        let times = [ for row in rows -> Double.Parse(row.Groups[1].Value, Globalization.CultureInfo.InvariantCulture) ]
        Assert.That(times, Is.EqualTo(List.sortDescending times))

    [<Test>]
    member _.``Parameterized tests report inputs and filter individual rows``() =
        use project = new PermissionDirectory("fscript-test-each-")
        File.WriteAllLines(Path.Combine(project.FullName, "each_test.fss"),
            [ "let rows = [(\"bad row\", (3, 10)); (\"good row\", (4, 8))]"
              "Test.each \"doubling\" rows (fun row ->"
              "    match row with"
              "    | (input, expected) -> Assert.equal expected (2 * input))"
              "Test.each \"strings\" [(\"another type\", \"hello\")] (fun value -> Assert.equal \"hello\" value)"
              "Test.case \"standalone\" (fun () -> Assert.equal 0 0)" ])
        let cli args = runCliRaw (findRepoRoot ()) project.FullName (["test"; "--no-default-externs"; "--permissions"; "None"] @ args) None
        let code, output, error = cli []
        Assert.That(code, Is.EqualTo(1), error)
        Assert.That(error, Does.Contain("doubling / bad row").And.Contain("Input: (3, 10)").And.Contain("Expected 10, got 6."))
        Assert.That(output, Does.Contain("doubling / good row").And.Contain("strings / another type").And.Contain("3 passed, 1 failed"))
        let filteredCode, filteredOutput, filteredError = cli ["--filter"; "doubling / good row"]
        Assert.That(filteredCode, Is.Zero, filteredError)
        Assert.That(filteredOutput, Does.Contain("1 passed, 0 failed"))
        Assert.That(filteredError, Is.Empty)

    [<Test>]
    member _.``Parameterized tests reject duplicate combined names``() =
        use project = new PermissionDirectory("fscript-test-each-")
        File.WriteAllLines(Path.Combine(project.FullName, "duplicate_test.fss"),
            [ "Test.case \"doubling / row\" (fun () -> ())"
              "Test.each \"doubling\" [(\"row\", 2)] (fun value -> Assert.equal 2 value)" ])
        let code, _, error = runCliRaw (findRepoRoot ()) project.FullName ["test"] None
        Assert.That(code, Is.EqualTo(1))
        Assert.That(error, Does.Contain("Duplicate test name 'doubling / row'."))

    [<Test>]
    member _.``Relative assertions check tails zero and finite operands``() =
        use project = new PermissionDirectory("fscript-test-relative-")
        File.WriteAllLines(Path.Combine(project.FullName, "relative_test.fss"),
            [ "let tiny = Float.pow 10.0 (0.0 - 200.0)"
              "let nonfinite = Float.exp 1000.0"
              "let large = Float.pow 10.0 308.0"
              "Test.case \"small fractional error\" (fun () -> Assert.relative 0.01 tiny (tiny * 1.001))"
              "Test.case \"large fractional error\" (fun () -> Assert.relative 0.01 tiny (tiny * 1.5))"
              "Test.case \"exact zero\" (fun () -> Assert.relative 0.0 0.0 0.0)"
              "Test.case \"nonzero versus zero\" (fun () -> Assert.relative 1.0 0.0 tiny)"
              "Test.case \"infinite operands\" (fun () -> Assert.relative 0.1 nonfinite nonfinite)"
              "Test.case \"invalid tolerance\" (fun () -> Assert.relative nonfinite 1.0 1.0)"
              "Test.case \"overflowing subtraction\" (fun () -> Assert.relative 2.0 large (0.0 - large))" ])
        let code, output, error = runCliRaw (findRepoRoot ()) project.FullName ["test"; "--no-default-externs"; "--permissions"; "None"] None
        Assert.That(code, Is.EqualTo(1), error)
        Assert.That(output, Does.Contain("3 passed, 4 failed"), error)
        Assert.That(error, Does.Contain("large fractional error").And.Contain("relative error").And.Contain("tolerance 0.01"))
        Assert.That(error, Does.Contain("zero reference requires an exact match"))
        Assert.That(error, Does.Contain("relative comparison requires finite values"))
        Assert.That(error, Does.Contain("Assert.relative requires a finite, nonnegative tolerance"))

    [<Test>]
    member _.``Option assertions unwrap values and diagnose mismatches``() =
        use project = new PermissionDirectory("fscript-test-options-")
        File.WriteAllLines(Path.Combine(project.FullName, "option_test.fss"),
            [ "Test.case \"unwraps int and string payloads\" (fun () ->"
              "    Assert.equal 42 (Assert.some (Some 42))"
              "    Assert.equal \"answer\" (Assert.some (Some \"answer\")))"
              "Test.case \"rejects unexpected None\" (fun () -> Assert.equal 42 (Assert.some None))"
              "Test.case \"rejects unexpected Some\" (fun () -> Assert.none (Some 42))"
              "Test.case \"accepts None after failures\" (fun () -> Assert.none None)" ])
        let code, output, error = runCliRaw (findRepoRoot ()) project.FullName ["test"; "--no-default-externs"; "--permissions"; "None"] None
        Assert.That(code, Is.EqualTo(1), error)
        Assert.That(output, Does.Contain("unwraps int and string payloads").And.Contain("accepts None after failures").And.Contain("2 passed, 2 failed"), error)
        Assert.That(error, Does.Contain("rejects unexpected None").And.Contain("Expected Some, got None."))
        Assert.That(error, Does.Contain("rejects unexpected Some").And.Contain("Expected None, got Some 42."))

    [<Test>]
    member _.``Test command reports initialization failures and continues with other files``() =
        use project = new PermissionDirectory("fscript-test-")
        File.WriteAllLines(Path.Combine(project.FullName, "a_test.fss"),
            [ "Test.case \"duplicate\" (fun () -> ())"
              "Test.case \"duplicate\" (fun () -> ())" ])
        File.WriteAllText(Path.Combine(project.FullName, "b_test.fss"), "Test.case \"other file\" (fun () -> Assert.equal 1 1)")
        let code, output, error = runCliRaw (findRepoRoot ()) project.FullName ["test"] None
        Assert.That(code, Is.EqualTo(1))
        Assert.That(error, Does.Contain("a_test.fss").And.Contain("Duplicate test name 'duplicate'"))
        Assert.That(output, Does.Contain("other file").And.Contain("1 passed, 1 failed"))

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``Refs compile and preserve mutation through aliases and closures``(target: string) =
        let root = findRepoRoot ()
        let folder = Directory.CreateTempSubdirectory("fscript-ref-")
        try
            let script = Path.Combine(folder.FullName, "ref.fss")
            File.WriteAllText(script, """
type State = { Value: Ref<int list> }
let state = { Value = Ref.create [] }
let alias = state.Value
let read () = Ref.get alias
let before = read ()
alias |> Ref.set [21; 42]
let words = Ref.create "hello"
Ref.set "world" words
let replace () =
    Ref.set "after" words
    Ref.get words
let snapshot = Ref.get words
let upper = String.toUpper snapshot
(before, read (), Ref.get words, replace (), upper, String.toUpper snapshot, String.toUpper (Ref.get words))
            """.Trim())
            let output = Path.Combine(folder.FullName, "out")
            let code, _, error = runCli root folder.FullName ["compile"; script; "--target"; target; "--output"; output] None
            Assert.That(code, Is.Zero, error)
            let start = ProcessStartInfo("dotnet", WorkingDirectory = folder.FullName,
                                         RedirectStandardOutput = true, RedirectStandardError = true)
            let args =
                if target = "dotnet" then [Path.Combine(output, "ref.dll")]
                else ["run"; "--project"; Path.Combine(output, "Program.csproj")]
            for arg in args do start.ArgumentList.Add(arg)
            use proc = new Process(StartInfo = start)
            proc.Start() |> ignore
            let stdout = proc.StandardOutput.ReadToEndAsync()
            let stderr = proc.StandardError.ReadToEndAsync()
            if not (proc.WaitForExit(60000)) then
                proc.Kill(true)
                Assert.Fail("Compiled reference did not finish.")
            Assert.That(proc.ExitCode, Is.Zero, stderr.GetAwaiter().GetResult())
            Assert.That(stdout.GetAwaiter().GetResult().Trim(), Is.EqualTo("([], [21;42], \"world\", \"after\", \"WORLD\", \"WORLD\", \"AFTER\")"))
        finally
            try folder.Delete(true) with _ -> ()

    [<TestCase("dotnet", "success")>]
    [<TestCase("csharp", "success")>]
    [<TestCase("dotnet", "worker failure")>]
    [<TestCase("dotnet", "closed mailbox")>]
    [<TestCase("dotnet", "list state")>]
    [<TestCase("dotnet", "empty mailbox")>]
    [<TestCase("dotnet", "independent callback")>]
    [<TestCase("csharp", "independent callback")>]
    [<TestCase("dotnet", "captured sender")>]
    [<TestCase("csharp", "captured sender")>]
    member _.``Mailbox compiles and runs through typed CLR bindings``(target: string, scenario: string) =
        let root = findRepoRoot ()
        let folder = Directory.CreateTempSubdirectory("fscript-mailbox-")
        try
            let script = Path.Combine(folder.FullName, "mailbox.fss")
            let source =
                match scenario with
                | "worker failure" ->
                    "let inbox = Mailbox.start 1 (fun (_: int) (_: int) -> raise \"handler failed\") 0\nMailbox.post 1 inbox\n42"
                | "closed mailbox" ->
                    "let inbox = Mailbox.start 1 (fun state message -> state + message) 0\nMailbox.finish inbox |> ignore\nMailbox.post 1 inbox"
                | "list state" ->
                    "let inbox = Mailbox.start 1 (fun state message -> message :: state) []\nMailbox.post 1 inbox\nMailbox.post 2 inbox\nMailbox.finish inbox"
                | "independent callback" ->
                    "let pair = (Mailbox.start 1 (fun state (message: int) -> state + message) 0, fun value -> value)\nlet (inbox, identity) = pair\nlet (alias, _) = pair\nMailbox.post 1 inbox\nMailbox.post 2 alias\n(identity 1, identity \"two\", Mailbox.finish inbox, Mailbox.finish alias)"
                | "captured sender" ->
                    "let make () =\n    let inbox = Mailbox.start 1 (fun state message -> message :: state) []\n    ((fun message -> Mailbox.post message inbox), (fun () -> Mailbox.finish inbox))\nlet (send, finish) = make ()\nsend 42\nfinish ()"
                | "empty mailbox" ->
                    "let inbox = Mailbox.start 1 (fun state _ -> state) 7\nMailbox.finish inbox"
                | _ -> File.ReadAllText(Path.Combine(root, "samples", "mailbox.fss"))
            File.WriteAllText(script, source)
            let output = Path.Combine(folder.FullName, "out")
            let code, _, error = runCli root folder.FullName ["compile"; script; "--target"; target; "--output"; output] None
            Assert.That(code, Is.Zero, error)
            let start = ProcessStartInfo("dotnet", WorkingDirectory = folder.FullName,
                                         RedirectStandardOutput = true, RedirectStandardError = true)
            if target = "dotnet" then start.ArgumentList.Add(Path.Combine(output, "mailbox.dll"))
            else
                let generated = File.ReadAllText(Path.Combine(output, "Program.cs"))
                Assert.That(generated, Does.Contain("MailboxInstance<"))
                Assert.That(File.Exists(Path.Combine(output, "RuntimeSDK.cs")), Is.False)
                for arg in ["run"; "--project"; Path.Combine(output, "Program.csproj")] do
                    start.ArgumentList.Add(arg)
            use proc = new Process(StartInfo = start)
            proc.Start() |> ignore
            let stdout = proc.StandardOutput.ReadToEndAsync()
            let stderr = proc.StandardError.ReadToEndAsync()
            if not (proc.WaitForExit(60000)) then
                proc.Kill(true)
                Assert.Fail("Compiled mailbox did not finish.")
            let errors = stderr.GetAwaiter().GetResult()
            match scenario with
            | "worker failure" ->
                Assert.That(proc.ExitCode, Is.Not.Zero)
                Assert.That(errors, Does.Contain("handler failed"))
            | "closed mailbox" ->
                Assert.That(proc.ExitCode, Is.Not.Zero)
                Assert.That(errors, Does.Contain("finished mailbox"))
            | _ ->
                Assert.That(proc.ExitCode, Is.Zero, errors)
                let expected =
                    match scenario with
                    | "list state" -> "[2;1]"
                    | "empty mailbox" -> "7"
                    | "independent callback" -> "(1, \"two\", 3, 3)"
                    | "captured sender" -> "[42]"
                    | _ -> "15"
                Assert.That(stdout.GetAwaiter().GetResult().Trim(), Is.EqualTo(expected))
        finally
            folder.Delete(true)

    [<Test>]
    member _.``Provider binaries reference SDK without interpreter implementation`` () =
        let assembly = typeof<FScript.Cli.Tests.Fixtures.Valid.ValidExternProvider>.Assembly
        let references = assembly.GetReferencedAssemblies() |> Array.map (fun reference -> reference.Name)
        Assert.That(references, Does.Contain("FScript.Extensibility"))
        Assert.That(references, Does.Not.Contain("FScript.Language"))
        Assert.That(references, Does.Not.Contain("FScript.Runtime"))

    [<Test>]
    member _.``Runs script file from positional path`` () =
        let repoRoot = findRepoRoot ()
        let tempScript = Path.Combine(Path.GetTempPath(), $"fscript-cli-{Guid.NewGuid():N}.fss")

        try
            File.WriteAllText(tempScript, "1 + 2")
            let code, stdout, stderr = runCli repoRoot repoRoot [ tempScript ] None
            Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
            Assert.That(stdout.Trim(), Is.EqualTo("3"))
        finally
            if File.Exists(tempScript) then File.Delete(tempScript)

    [<Test>]
    member _.``Runs piped stdin script with root override`` () =
        let repoRoot = findRepoRoot ()
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fscript-cli-root-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempRoot) |> ignore

        try
            let filePath = Path.Combine(tempRoot, "a.txt")
            File.WriteAllText(filePath, "hello")

            let code, stdout, stderr =
                runCli repoRoot tempRoot [ "-r"; "." ] (Some "Fs.exists \"a.txt\"")

            Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
            Assert.That(stdout.Trim(), Is.EqualTo("true"))
        finally
            if Directory.Exists(tempRoot) then Directory.Delete(tempRoot, true)

    [<Test>]
    member _.``Prints version with version command`` () =
        let repoRoot = findRepoRoot ()
        let code, stdout, stderr = runCli repoRoot repoRoot [ "version" ] None

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(Regex.IsMatch(stdout.Trim(), "^\\d+\\.\\d+\\.\\d+"), Is.True)

    [<Test>]
    member _.``Compiles a whole program to versioned IR`` () =
        let repoRoot = findRepoRoot ()
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fscript-compile-ir-{Guid.NewGuid():N}")
        let script = Path.Combine(tempRoot, "program.fss")
        let output = Path.Combine(tempRoot, "out")
        try
            Directory.CreateDirectory(tempRoot) |> ignore
            File.WriteAllText(script, "let add x y = x + y\nadd 1 2")
            let code, progress, stderr = runCli repoRoot repoRoot [ "compile"; script; "--target"; "ir"; "--output"; output ] None
            Assert.That(code, Is.EqualTo(0), stderr)
            Assert.That(progress, Does.Contain("to IR..."))
            Assert.That(progress, Does.Contain("Writing IR artifact..."))
            Assert.That(progress, Does.Contain("Compiled successfully in"))
            Assert.That(progress, Does.Contain(Path.Combine(output, "program.fsir")))
            let artifact = Path.Combine(output, "program.fsir")
            Assert.That(File.Exists artifact, Is.True)
            let expected = File.ReadAllBytes(artifact)
            Assert.That(File.ReadAllText(artifact), Does.Contain("\"format\": \"fscript-lir\""))
            File.WriteAllText(artifact, "stale")
            let secondCode, _, secondError = runCli repoRoot repoRoot [ "compile"; script; "--target"; "ir"; "--output"; output ] None
            Assert.That(secondCode, Is.EqualTo(0), secondError)
            Assert.That(File.ReadAllBytes(artifact) = expected, Is.True, "IR compilation must deterministically replace an existing artifact")
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``Native targets produce independently runnable programs with FFI`` (target: string) =
        let repoRoot = findRepoRoot ()
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fscript-native-cli-{Guid.NewGuid():N}")
        Directory.CreateDirectory(tempRoot) |> ignore
        try
            let script=Path.Combine(tempRoot,"native.fss")
            File.WriteAllText(script,"Console.writeLine (Int.toString Ext.answer)")
            let output=Path.Combine(tempRoot,"output")
            let code,_,error=runCli repoRoot tempRoot ["compile";script;"--target";target;"--output";output;"--no-result";"--extern-assembly";validProviderAssemblyPath()] None
            Assert.That(code,Is.Zero,error)
            let start=ProcessStartInfo("dotnet",WorkingDirectory=tempRoot,RedirectStandardOutput=true,RedirectStandardError=true)
            if target="dotnet" then start.ArgumentList.Add(Path.Combine(output,"native.dll"))
            else
                start.ArgumentList.Add("run")
                start.ArgumentList.Add("--project")
                start.ArgumentList.Add(Path.Combine(output,"Program.csproj"))
            use proc=new Process(StartInfo=start)
            proc.Start() |> ignore
            let stdout=proc.StandardOutput.ReadToEnd()
            let stderr=proc.StandardError.ReadToEnd()
            proc.WaitForExit()
            Assert.That(proc.ExitCode,Is.Zero,stdout+stderr)
            Assert.That(stdout.Trim(),Is.EqualTo("42"))
            Assert.That(File.Exists(Path.Combine(output,"FScript.Runtime.dll")),Is.False)
        finally Directory.Delete(tempRoot,true)

    [<Test>]
    member _.``Pure provider calls and their dependencies are pruned from native output`` () =
        let root=findRepoRoot ()
        let directory=Path.Combine(Path.GetTempPath(),"fscript-pure-provider-"+Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        try
            let script=Path.Combine(directory,"pure.fss")
            File.WriteAllText(script,"let discarded = Ext.readCounter (Ext.createCounter 7)\n42")
            let output=Path.Combine(directory,"output")
            let args=["compile";script;"--target";"dotnet";"--output";output;"--no-result";"--extern-assembly";validProviderAssemblyPath()]
            let code,_,error=runCli root directory args None
            Assert.That(code,Is.Zero,error)
            Assert.That(Directory.GetFiles(output) |> Array.map Path.GetFileName,Is.EquivalentTo([|"pure.dll";"pure.runtimeconfig.json"|]))
            let start=ProcessStartInfo("dotnet",RedirectStandardOutput=true,RedirectStandardError=true)
            start.ArgumentList.Add(Path.Combine(output,"pure.dll"))
            use proc=new Process(StartInfo=start)
            proc.Start() |> ignore
            let stdout=proc.StandardOutput.ReadToEnd()
            let stderr=proc.StandardError.ReadToEnd()
            proc.WaitForExit()
            Assert.That(proc.ExitCode,Is.Zero,stderr)
            Assert.That(stdout,Is.Empty)
            let irOutput=Path.Combine(directory,"ir")
            let code,_,error=runCli root directory ["compile";script;"--target";"ir";"--output";irOutput;"--extern-assembly";validProviderAssemblyPath()] None
            Assert.That(code,Is.Zero,error)
            Assert.That(File.ReadAllText(Path.Combine(irOutput,"pure.fsir")),Does.Contain("\"pure\": true"))
        finally Directory.Delete(directory,true)

    [<TestCase("dotnet", "main.dll")>]
    [<TestCase("ir", "main.fsir")>]
    [<TestCase("csharp", "Program.csproj")>]
    member _.``Compile uses manifest backend with conventional output and CLI overrides``(backend: string, artifact: string) =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), "fscript-compile-config-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        try
            let script = Path.Combine(directory, "main.fss")
            File.WriteAllText(script, "42")
            File.WriteAllText(Path.Combine(directory, "fscript.toml"), $"[compile]\nbackend = '{backend}'")
            let code, _, error = runCli repo repo ["compile";script] None
            Assert.That(code, Is.Zero, error)
            Assert.That(File.Exists(Path.Combine(directory, "bin", "main", backend, artifact)), Is.True)
            let output = Path.Combine(directory, "override")
            let code, _, error = runCli repo repo ["compile";script;"--target";"ir";"--output";output] None
            Assert.That(code, Is.Zero, error)
            Assert.That(File.Exists(Path.Combine(output, "main.fsir")), Is.True)
            let code, _, error = runCli repo repo ["compile";script;"--no-config"] None
            Assert.That(code, Is.Zero, error)
            Assert.That(File.Exists(Path.Combine(directory, "bin", "main", "dotnet", "main.dll")), Is.True)
        finally Directory.Delete(directory, true)

    [<Test>]
    member _.``Explicit compile manifest output resolves beside that manifest rather than cwd or script``() =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), "fscript-compile-output-" + Guid.NewGuid().ToString("N"))
        let configDirectory = Path.Combine(directory, "config")
        Directory.CreateDirectory(configDirectory) |> ignore
        try
            let script = Path.Combine(directory, "main.fss")
            File.WriteAllText(script, "42")
            let config = Path.Combine(configDirectory, "project.toml")
            File.WriteAllText(config, "[compile]\nbackend = 'ir'\noutput = 'artifacts'")
            let code, _, error = runCli repo repo ["compile";script;"--config";Path.GetRelativePath(repo, config)] None
            Assert.That(code, Is.Zero, error)
            Assert.That(File.Exists(Path.Combine(configDirectory, "artifacts", "main.fsir")), Is.True)
        finally Directory.Delete(directory, true)

    [<TestCase("unknown")>]
    [<TestCase("go")>]
    [<TestCase("GO")>]
    member _.``Invalid compile target does not create output`` (target: string) =
        let repoRoot = findRepoRoot ()
        let tempRoot = Path.Combine(Path.GetTempPath(), $"fscript-compile-invalid-{Guid.NewGuid():N}")
        let script = Path.Combine(tempRoot, "program.fss")
        let output = Path.Combine(tempRoot, "out")
        try
            Directory.CreateDirectory(tempRoot) |> ignore
            File.WriteAllText(script, "1")
            let code, _, stderr = runCli repoRoot repoRoot [ "compile"; script; "--target"; target; "--output"; output ] None
            Assert.That(code, Is.EqualTo(1))
            Assert.That(stderr, Does.Contain("Usage: fscript compile"))
            Assert.That(Directory.Exists(output), Is.False)
        finally
            if Directory.Exists tempRoot then Directory.Delete(tempRoot, true)

    [<TestCase("csharp", "--single-file")>]
    [<TestCase("csharp", "--aot")>]
    [<TestCase("ir", "--single-file")>]
    [<TestCase("dotnet", "--runtime")>]
    [<TestCase("dotnet", "--size-optimized")>]
    [<TestCase("csharp", "--size-optimized")>]
    member _.``Executable options reject invalid combinations before creating output`` (target: string, flag: string) =
        let root=findRepoRoot ()
        let output=Path.Combine(Path.GetTempPath(),"fscript-invalid-publish-"+Guid.NewGuid().ToString("N"))
        let code,_,error=runCli root root ["compile";Path.Combine(root,"samples","hello.fss");"--target";target;"--output";output;flag] None
        Assert.That(code,Is.EqualTo(1),error)
        Assert.That(Directory.Exists output,Is.False)

    [<TestCase("--single-file")>]
    [<TestCase("--aot")>]
    member _.``Explicit runtime options still require a value`` flag =
        let root=findRepoRoot ()
        let output=Path.Combine(Path.GetTempPath(),"fscript-missing-rid-"+Guid.NewGuid().ToString("N"))
        let code,_,error=runCli root root ["compile";Path.Combine(root,"samples","hello.fss");"--target";"dotnet";"--output";output;flag;"--runtime"] None
        Assert.That(code,Is.EqualTo(1),error)
        Assert.That(error,Does.Contain("--runtime requires a value"))
        Assert.That(Directory.Exists output,Is.False)

    [<TestCase("darwin-arm64", false)>]
    [<TestCase("darwin-arm64", true)>]
    [<TestCase("unknown-rid", false)>]
    member _.``Invalid runtime identifiers report a FScript diagnostic without SDK publishing`` (rid: string, aot: bool) =
        let root=findRepoRoot ()
        let output=Path.Combine(Path.GetTempPath(),"fscript-invalid-rid-"+Guid.NewGuid().ToString("N"))
        try
            let flags=if aot then ["--single-file";"--aot"] else ["--single-file"]
            let code,_,error=runCli root root (["compile";Path.Combine(root,"samples","hello.fss");"--target";"dotnet";"--output";output;"--runtime";rid] @ flags) None
            Assert.That(code,Is.EqualTo(4),error)
            Assert.That(error,Does.Contain("FSN7101"))
            Assert.That(error,Does.Contain($"'{rid}'"))
            Assert.That(error,Does.Contain("osx-arm64"))
            Assert.That(error,Does.Not.Contain("NETSDK"))
            Assert.That((if Directory.Exists output then Directory.GetFiles(output) else [||]),Is.Empty)
        finally
            if Directory.Exists output then Directory.Delete(output,true)

    [<TestCase("--single-file", false)>]
    [<TestCase("--aot", false)>]
    [<TestCase("--single-file", true)>]
    [<TestCase("--aot", true)>]
    [<TestCase("--size-optimized", false)>]
    member _.``Self contained executables support default and explicit runtimes and run alone`` (flag: string, ffi: bool) =
        let root=findRepoRoot ()
        let directory=Path.Combine(Path.GetTempPath(),"fscript-contained-"+Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        try
            let script=Path.Combine(directory,"native.fss")
            let output=Path.Combine(directory,"output")
            let standalone=Path.Combine(directory,"standalone")
            Directory.CreateDirectory(standalone) |> ignore
            let source=if ffi then "Console.writeLine (Int.toString (Ext.readCounter (Ext.createCounter (Ext.answer - 1)) + 1))\n42" else "Console.writeLine (Option.defaultValue \"missing\" (Json.serialize \"hello\"))\nConsole.writeLine (Option.defaultValue \"missing\" Env.ScriptName)\nConsole.writeLine $\"{Env.Arguments}\""
            File.WriteAllText(script,"Env.setExitCode 7\n"+source)
            let flagArgs=
                if flag="--size-optimized" then
                    let configuredOutput = output.Replace('\\', '/')
                    File.WriteAllText(Path.Combine(directory, "fscript.toml"), $"[compile]\nbackend = 'dotnet'\naot = true\nsize-optimized = true\noutput = '{configuredOutput}'")
                    []
                else [flag]
            let runtimeArgs=if ffi then ["--runtime";System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier] else []
            let compileArgs = if flag="--size-optimized" then ["compile";script;"--no-result"] else ["compile";script;"--target";"dotnet";"--output";output;"--no-result"]
            let args=compileArgs @ flagArgs @ runtimeArgs @ (if ffi then ["--extern-assembly";validProviderAssemblyPath()] else [])
            let code,progress,error=runCli root directory args None
            Assert.That(code,Is.Zero,error)
            Assert.That(progress,Does.Contain("Generating .NET assembly..."))
            let mode=if flag<>"--single-file" then "Native AOT" else "self-contained single-file"
            Assert.That(progress,Does.Contain($"Publishing {mode} executable for"))
            Assert.That(progress,Does.Contain("Compiled successfully in"))
            let name="native"+(if OperatingSystem.IsWindows() then ".exe" else "")
            let files=Directory.GetFiles(output)
            Assert.That(files.Length,Is.EqualTo(1))
            let executable=Path.Combine(standalone,name)
            File.Copy(Path.Combine(output,name),executable)
            if not (OperatingSystem.IsWindows()) then File.SetUnixFileMode(executable,File.GetUnixFileMode(Path.Combine(output,name)))
            Directory.Delete(output,true)
            File.Delete(script)
            let start=ProcessStartInfo(executable,WorkingDirectory=standalone,RedirectStandardOutput=true,RedirectStandardError=true)
            start.ArgumentList.Add("hello")
            let missingRuntime=Path.Combine(directory,"missing-runtime")
            start.Environment.["DOTNET_ROOT"] <- missingRuntime
            start.Environment.["DOTNET_ROOT_ARM64"] <- missingRuntime
            start.Environment.["DOTNET_ROOT_X64"] <- missingRuntime
            start.Environment.["DOTNET_MULTILEVEL_LOOKUP"] <- "0"
            use proc=new Process(StartInfo=start)
            proc.Start() |> ignore
            let stdout=proc.StandardOutput.ReadToEnd()
            let stderr=proc.StandardError.ReadToEnd()
            Assert.That(proc.WaitForExit(60000),Is.True)
            Assert.That(proc.ExitCode,Is.EqualTo(7),stdout+stderr)
            let expected=if ffi then "42" else "\"hello\"\n"+name+"\n[hello]"
            Assert.That(stdout.Replace("\r\n","\n").Trim(),Is.EqualTo(expected))
        finally Directory.Delete(directory,true)

    [<Test>]
    member _.``No args with redirected stdin executes stdin mode`` () =
        let repoRoot = findRepoRoot ()
        let code, stdout, stderr = runCli repoRoot repoRoot [] (Some "40 + 2")

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(stdout.Trim(), Is.EqualTo("42"))

    [<Test>]
    member _.``File mode exposes Environment script name and arguments`` () =
        let repoRoot = findRepoRoot ()
        let tempScript = Path.Combine(Path.GetTempPath(), $"fscript-cli-env-{Guid.NewGuid():N}.fss")
        let scriptSource =
            "match Env.ScriptName with\n"
            + "| Some name -> Console.writeLine name\n"
            + "| None -> Console.writeLine \"none\"\n"
            + "type Wrapper = { Value: Environment }\n"
            + "let wrapped = { Value = Env }\n"
            + "Console.writeLine $\"{wrapped.Value.Arguments |> List.length}\"\n"
            + "for arg in Env.Arguments do\n"
            + "  Console.writeLine arg\n"
            + "()\n"

        try
            File.WriteAllText(tempScript, scriptSource)

            let code, stdout, stderr = runCli repoRoot repoRoot [ tempScript; "--"; "10"; "abc" ] None
            let lines = stdout.Replace("\r\n", "\n").Trim().Split('\n')

            Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
            Assert.That(lines.[0], Is.EqualTo(Path.GetFileName(tempScript)))
            Assert.That(lines.[1], Is.EqualTo("2"))
            Assert.That(lines.[2], Is.EqualTo("10"))
            Assert.That(lines.[3], Is.EqualTo("abc"))
            Assert.That(lines.[4], Is.EqualTo("()"))
        finally
            if File.Exists(tempScript) then File.Delete(tempScript)

    [<Test>]
    member _.``Stdin mode exposes Environment arguments with separator`` () =
        let repoRoot = findRepoRoot ()
        let source =
            "match Env.ScriptName with\n"
            + "| Some _ -> Console.writeLine \"unexpected\"\n"
            + "| None -> Console.writeLine \"none\"\n"
            + "for arg in Env.Arguments do\n"
            + "  Console.writeLine arg\n"
            + "()\n"

        let code, stdout, stderr = runCli repoRoot repoRoot [ "--"; "x"; "y" ] (Some source)
        let lines = stdout.Replace("\r\n", "\n").Trim().Split('\n')

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(lines.[0], Is.EqualTo("none"))
        Assert.That(lines.[1], Is.EqualTo("x"))
        Assert.That(lines.[2], Is.EqualTo("y"))
        Assert.That(lines.[3], Is.EqualTo("()"))

    [<Test>]
    member _.``Script arguments require separator`` () =
        let repoRoot = findRepoRoot ()
        let tempScript = Path.Combine(Path.GetTempPath(), $"fscript-cli-separator-{Guid.NewGuid():N}.fss")

        try
            File.WriteAllText(tempScript, "1")
            let code, _, stderr = runCli repoRoot repoRoot [ tempScript; "10" ] None

            Assert.That(code, Is.Not.EqualTo(0))
            Assert.That(stderr, Does.Contain("parameter '<path>' should appear after all other arguments"))
        finally
            if File.Exists(tempScript) then File.Delete(tempScript)

    [<Test>]
    member _.``No-default-externs disables runtime Registry externs`` () =
        let repoRoot = findRepoRoot ()
        let code, _, stderr = runCli repoRoot repoRoot [ "--no-default-externs" ] (Some "Fs.exists \"a.txt\"")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("Unbound variable 'Fs'"))

    [<Test>]
    member _.``No-default-externs disables Task externs`` () =
        let repoRoot = findRepoRoot ()
        let code, _, stderr = runCli repoRoot repoRoot [ "--no-default-externs" ] (Some "Task.spawn (fun () -> 1)")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("Unbound variable 'Task'"))

    [<Test>]
    member _.``Loads extern provider assembly and invokes exported extern`` () =
        let repoRoot = findRepoRoot ()
        let providerAssembly = validProviderAssemblyPath ()
        let code, stdout, stderr = runCli repoRoot repoRoot [ "--extern-assembly"; providerAssembly ] (Some "Ext.answer")

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(stdout.Trim(), Is.EqualTo("42"))

    [<Test>]
    member _.``Dedupes duplicate extern assembly paths`` () =
        let repoRoot = findRepoRoot ()
        let providerAssembly = validProviderAssemblyPath ()
        let code, stdout, stderr =
            runCli repoRoot repoRoot [ "--extern-assembly"; providerAssembly; "--extern-assembly"; providerAssembly ] (Some "Ext.answer")

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(stdout.Trim(), Is.EqualTo("42"))

    [<Test>]
    member _.``Supports extern provider methods that accept HostContext`` () =
        let repoRoot = findRepoRoot ()
        let providerAssembly = validProviderAssemblyPath ()
        let code, stdout, stderr = runCli repoRoot repoRoot [ "--extern-assembly"; providerAssembly ] (Some "Ext.rootDirectory")

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(stdout.Trim(), Is.EqualTo($"\"{repoRoot}\""))

    [<Test>]
    member _.``Fails fast on extern name conflicts with defaults`` () =
        let repoRoot = findRepoRoot ()
        let providerAssembly = conflictProviderAssemblyPath ()
        let code, _, stderr =
            runCli repoRoot repoRoot [ "--extern-assembly"; providerAssembly ] (Some "1")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("External function name conflicts detected"))
        Assert.That(stderr, Does.Contain("Fs.exists"))

    [<Test>]
    member _.``Fails when extern provider signature is invalid`` () =
        let repoRoot = findRepoRoot ()
        let providerAssembly = invalidProviderAssemblyPath ()
        let code, _, stderr =
            runCli repoRoot repoRoot [ "--extern-assembly"; providerAssembly ] (Some "1")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("Invalid extern provider"))

    [<Test>]
    member _.``Fails when extern assembly path does not exist`` () =
        let repoRoot = findRepoRoot ()
        let bogusPath = Path.Combine(Path.GetTempPath(), $"fscript-missing-{Guid.NewGuid():N}.dll")
        let code, _, stderr = runCli repoRoot repoRoot [ "--extern-assembly"; bogusPath ] (Some "1")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("Extern assembly not found"))

    [<Test>]
    member _.``Fails when assembly has no extern providers`` () =
        let repoRoot = findRepoRoot ()
        let runtimeAssemblyPath = typeof<HostContext>.Assembly.Location
        let code, _, stderr = runCli repoRoot repoRoot [ "--extern-assembly"; runtimeAssemblyPath ] (Some "1")

        Assert.That(code, Is.Not.EqualTo(0))
        Assert.That(stderr, Does.Contain("No [<FScriptExternProvider>] methods found"))

    [<Test>]
    member _.``Basic sample runs hello world program`` () =
        let repoRoot = findRepoRoot ()
        let scriptPath = basicSampleScriptPath repoRoot
        let code, stdout, stderr = runCli repoRoot repoRoot [ scriptPath; "--"; "helloworld.bas" ] None
        let normalized = stdout.Replace("\r\n", "\n").Trim()

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(normalized, Is.EqualTo("HELLO WORLD\n()"))

    [<Test>]
    member _.``Basic sample runs control flow program`` () =
        let repoRoot = findRepoRoot ()
        let scriptPath = basicSampleScriptPath repoRoot
        let code, stdout, stderr = runCli repoRoot repoRoot [ scriptPath; "--"; "controlflow.bas" ] None
        let normalized = stdout.Replace("\r\n", "\n").Trim()

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(normalized, Is.EqualTo("6\nDONE\n()"))

    [<Test>]
    member _.``Basic sample requires a BASIC file argument`` () =
        let repoRoot = findRepoRoot ()
        let scriptPath = basicSampleScriptPath repoRoot
        let code, _, stderr = runCli repoRoot repoRoot [ scriptPath ] None

        Assert.That(code, Is.EqualTo(3))
        Assert.That(stderr, Does.Contain("Usage: basic.fss <program.bas>"))
        Assert.That(stderr, Does.Not.Contain("Usage: fscript"))

    [<Test>]
    member _.``Compiled usage identifies its standalone assembly`` () =
        let repoRoot=findRepoRoot ()
        let output=Path.Combine(Path.GetTempPath(),"fscript-usage-native-"+Guid.NewGuid().ToString("N"))
        let script=Path.Combine(output,"usage.fss")
        let compiled=Path.Combine(output,"compiled")
        try
            Directory.CreateDirectory(output) |> ignore
            File.WriteAllText(script, "let programName = Option.defaultValue \"usage\" Env.ScriptName\nif true then raise $\"Usage: {programName} <input>\" else 0")
            let code,_,error=runCli repoRoot repoRoot ["compile";script;"--target";"dotnet";"--output";compiled] None
            Assert.That(code,Is.Zero,error)
            let start=ProcessStartInfo("dotnet",WorkingDirectory=repoRoot,RedirectStandardOutput=true,RedirectStandardError=true)
            start.ArgumentList.Add(Path.Combine(compiled,"usage.dll"))
            use proc=new Process(StartInfo=start)
            proc.Start() |> ignore
            let stdout=proc.StandardOutput.ReadToEnd()
            let stderr=proc.StandardError.ReadToEnd()
            proc.WaitForExit()
            Assert.That(proc.ExitCode,Is.Not.Zero,stdout+stderr)
            Assert.That(stderr,Does.Contain("Usage: usage.dll <input>"))
            Assert.That(stderr,Does.Not.Contain("Usage: fscript"))
        finally
            if Directory.Exists(output) then Directory.Delete(output,true)

    [<Test>]
    member _.``Basic sample reports invalid BASIC source`` () =
        let repoRoot = findRepoRoot ()
        let scriptPath = basicSampleScriptPath repoRoot
        let sampleDir = basicSampleDirectory repoRoot
        let invalidProgramName = $"invalid-{Guid.NewGuid():N}.bas"
        let invalidProgramPath = Path.Combine(sampleDir, invalidProgramName)

        try
            File.WriteAllText(invalidProgramPath, "10 IF 1 THEN\n20 END")
            let code, _, stderr = runCli repoRoot repoRoot [ scriptPath; "--"; invalidProgramName ] None

            Assert.That(code, Is.EqualTo(3))
            Assert.That(stderr, Does.Contain("Invalid BASIC line 10"))
        finally
            if File.Exists(invalidProgramPath) then File.Delete(invalidProgramPath)

    [<Test>]
    member _.``Basic sample supports INPUT through Console.readLine`` () =
        let repoRoot = findRepoRoot ()
        let scriptPath = basicSampleScriptPath repoRoot
        let code, stdout, stderr = runCli repoRoot repoRoot [ scriptPath; "--"; "input.bas" ] (Some "Ada\n")
        let normalized = stdout.Replace("\r\n", "\n").Trim()

        Assert.That(code, Is.EqualTo(0), $"stderr: {stderr}")
        Assert.That(normalized, Is.EqualTo("WHAT IS YOUR NAME?\nHELLO Ada\n()"))

    [<Test>]
    member _.``Provider unions support qualified construction and matching in CLI`` () =
        let repoRoot = findRepoRoot ()
        let source = "match Ext.mode (Protocol.Mode.Enabled 42) with | Enabled n -> n | Disabled -> 0"
        let code, stdout, stderr = runCli repoRoot repoRoot ["--extern-assembly"; validProviderAssemblyPath ()] (Some source)
        Assert.That(code, Is.EqualTo(0), stderr)
        Assert.That(stdout.Trim(), Is.EqualTo("42"))

    [<Test>]
    member _.``Host-managed extension works in stdin mode`` () =
        let repoRoot = findRepoRoot ()
        let code, stdout, stderr = runCli repoRoot repoRoot ["--extern-assembly"; validProviderAssemblyPath ()] (Some "let retain x =\n    let v = x.Value\n    x\nExt.acceptNode (retain (Ext.node 42))")
        Assert.That(code, Is.EqualTo(0), stderr)
        Assert.That(stdout.Trim(), Is.EqualTo("42"))

    [<Test>]
    member _.``Host-managed extension works in file mode and rejects construction`` () =
        let repoRoot = findRepoRoot ()
        let path = Path.Combine(Path.GetTempPath(), $"fscript-host-managed-{Guid.NewGuid():N}.fss")
        try
            File.WriteAllText(path, "Ext.acceptNode (Ext.node 42)")
            let code, stdout, stderr = runCli repoRoot repoRoot ["--extern-assembly"; validProviderAssemblyPath (); path] None
            Assert.That(code, Is.EqualTo(0), stderr)
            Assert.That(stdout.Trim(), Is.EqualTo("42"))
            File.WriteAllText(path, "Ext.acceptNode {| Value = 42 |}")
            let code, _, stderr = runCli repoRoot repoRoot ["--extern-assembly"; validProviderAssemblyPath (); path] None
            Assert.That(code, Is.EqualTo(2), stderr)
        finally
            if File.Exists path then File.Delete path

    [<Test>]
    member _.``Configuration loads providers in file and stdin modes from a different directory`` () =
        let repo = findRepoRoot ()
        let dir = Path.Combine(Path.GetTempPath(), $"fscript-environment-{Guid.NewGuid():N}")
        Directory.CreateDirectory(dir) |> ignore
        try
            let manifest = Path.Combine(dir, "fscript.toml")
            let assembly = validProviderAssemblyPath ()
            let relativeAssembly = Path.GetRelativePath(dir, assembly).Replace("\\", "/")
            File.WriteAllText(manifest, $"[runtime]\nroot = '.'\nextern-assemblies = ['{relativeAssembly}']")
            let script = Path.Combine(dir, "script.fss")
            File.WriteAllText(script, "Ext.acceptNode (Ext.node Ext.answer)")
            for args, input in [ ["--config"; manifest; script], None
                                 ["-c"; manifest], Some "Ext.acceptNode (Ext.node Ext.answer)"
                                 ["-c"; manifest; "--extern-assembly"; assembly], Some "Ext.answer" ] do
                let code, output, error = runCli repo repo args input
                Assert.That(code, Is.EqualTo(0), error)
                Assert.That(output.Trim(), Is.EqualTo("42"))
            let code, output, error = runCli repo repo ["-c"; manifest] (Some "Ext.rootDirectory")
            Assert.That(code, Is.EqualTo(0), error)
            Assert.That(output, Does.Contain(dir))
            let code, output, error = runCli repo repo ["-c"; manifest; "--root"; repo] (Some "Ext.rootDirectory")
            Assert.That(code, Is.EqualTo(0), error)
            Assert.That(output, Does.Contain(repo))
        finally Directory.Delete(dir, true)

    [<Test>]
    member _.``Discovered invalid manifests fail before execution and can be disabled`` () =
        let repo = findRepoRoot ()
        let dir = Path.Combine(Path.GetTempPath(), $"fscript-environment-{Guid.NewGuid():N}")
        Directory.CreateDirectory(dir) |> ignore
        try
            let manifest = Path.Combine(dir, "fscript.toml")
            File.WriteAllText(manifest, "[project]\nentry = 'unused.fss'")
            let code, output, error = runCli repo dir [] (Some "42")
            Assert.That(code, Is.Not.EqualTo(0))
            Assert.That(output, Is.Empty)
            Assert.That(error, Does.Contain("project"))
            let code, output, error = runCli repo dir ["--no-config"] (Some "42")
            Assert.That(code, Is.EqualTo(0), error)
            Assert.That(output.Trim(), Is.EqualTo("42"))
            let code, _, error = runCli repo dir ["--config"; manifest] (Some "42")
            Assert.That(code, Is.Not.EqualTo(0))
            Assert.That(error, Does.Contain("project"))
            File.WriteAllText(manifest, "[runtime]\ndefault-externs = false")
            let code, _, error = runCli repo dir ["-c"; manifest] (Some "Console.writeLine \"test\"")
            Assert.That(code, Is.Not.EqualTo(0))
            Assert.That(error, Does.Contain("Console"))
        finally Directory.Delete(dir, true)

    [<Test>]
    member _.``Compile failure reports its phase without claiming success`` () =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), "fscript-progress-failure-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        try
            let script = Path.Combine(directory, "broken.fss")
            let output = Path.Combine(directory, "output")
            File.WriteAllText(script, "missingFunction 42")
            let code, progress, error = runCli repo repo ["compile"; script; "--target"; "dotnet"; "--output"; output] None
            Assert.That(code, Is.EqualTo(4))
            Assert.That(progress, Does.Contain("Compiling"))
            Assert.That(progress, Does.Not.Contain("Compiled successfully"))
            Assert.That(progress, Does.Not.Contain("Publishing"))
            Assert.That(error, Does.Contain("missingFunction"))
            Assert.That(Directory.Exists(output), Is.False)
        finally Directory.Delete(directory, true)

    [<Test>]
    member _.``Provider data records can be constructed and updated by scripts`` () =
        let repo = findRepoRoot ()
        let source = "let point = { X = 1 }\nExt.acceptPoint { point with X = 42 }"
        let code, output, error = runCli repo repo ["--extern-assembly"; validProviderAssemblyPath ()] (Some source)
        Assert.That(code, Is.EqualTo(0), error)
        Assert.That(output.Trim(), Is.EqualTo("42"))

    [<TestCase("analyze")>]
    [<TestCase("ir")>]
    [<TestCase("csharp")>]
    [<TestCase("dotnet")>]
    member _.``Analysis and compilation discover providers beside the entry script`` (command: string) =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), $"fscript-command-config-{Guid.NewGuid():N}")
        Directory.CreateDirectory(directory) |> ignore
        try
            let providerFile = Path.GetFileName(validProviderAssemblyPath ())
            File.Copy(validProviderAssemblyPath (), Path.Combine(directory, providerFile))
            File.WriteAllText(Path.Combine(directory, "fscript.toml"), $"[runtime]\npermissions = ['Native']\nextern-assemblies = ['{providerFile}']")
            let script = Path.Combine(directory, "main.fss")
            File.WriteAllText(script, "Ext.answer")
            let args = if command = "analyze" then [command; script] else ["compile"; script; "--target"; command; "--output"; Path.Combine(directory, "out")]
            let code, progress, error = runCli repo repo args None
            Assert.That(code, Is.Zero, error)
            if command <> "analyze" then Assert.That(progress, Does.Contain(Path.Combine(directory, "fscript.toml")))
            let code, _, error = runCli repo repo (args @ ["--no-config"]) None
            Assert.That(code, Is.Not.Zero)
            Assert.That(error, Does.Contain("Ext"))
            // Explicit flag paths resolve from cwd, even with an entry script elsewhere.
            let relativeManifest = Path.GetRelativePath(repo, Path.Combine(directory, "fscript.toml"))
            let code, _, error = runCli repo repo (args @ ["--config"; relativeManifest]) None
            Assert.That(code, Is.Zero, error)
        finally Directory.Delete(directory, true)

    [<Test>]
    member _.``Published single file CLI analyzes and compiles configured FFI`` () =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), $"fscript-published-cli-{Guid.NewGuid():N}")
        Directory.CreateDirectory(directory) |> ignore
        let run executable arguments =
            let start = ProcessStartInfo(executable, WorkingDirectory=repo, RedirectStandardOutput=true, RedirectStandardError=true, UseShellExecute=false)
            for argument in arguments do start.ArgumentList.Add(argument)
            // Keep extraction isolated so cleanup also verifies the compiler releases its files.
            start.Environment.["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] <- Path.Combine(directory, "extracted")
            // Reused MSBuild workers inherit redirected pipes and can prevent EOF after publish exits.
            start.Environment.["MSBUILDDISABLENODEREUSE"] <- "1"
            use proc = Process.Start(start) |> nonNull
            let stdout = proc.StandardOutput.ReadToEndAsync()
            let stderr = proc.StandardError.ReadToEndAsync()
            if not (proc.WaitForExit(120000)) then proc.Kill(true); Assert.Fail("Published CLI command timed out.")
            proc.ExitCode, stdout.Result, stderr.Result
        try
            let published = Path.Combine(directory, "cli")
            let code, output, error = run "dotnet" ["publish"; Path.Combine(repo, "src", "FScript", "FScript.fsproj"); "-c"; "Release"; "-r"; System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier; "--self-contained"; "true"; "-p:PublishSingleFile=true"; "-o"; published]
            Assert.That(code, Is.Zero, output + error)
            let executable = Path.Combine(published, if OperatingSystem.IsWindows() then "fscript.exe" else "fscript")
            let script = Path.Combine(directory, "answer.fss")
            let providerFile = Path.GetFileName(validProviderAssemblyPath ())
            File.Copy(validProviderAssemblyPath (), Path.Combine(directory, providerFile))
            File.WriteAllText(Path.Combine(directory, "fscript.toml"), $"[runtime]\npermissions = ['Native']\nextern-assemblies = ['{providerFile}']")
            File.WriteAllText(script, "Ext.answer")
            let code, _, error = run executable ["analyze"; script]
            Assert.That(code, Is.Zero, error)
            for target in ["csharp"; "dotnet"] do
                let outputDirectory = Path.Combine(directory, target)
                let code, _, error = run executable ["compile"; script; "--target"; target; "--output"; outputDirectory]
                Assert.That(code, Is.Zero, error)
                let args = if target = "dotnet" then [Path.Combine(outputDirectory, "answer.dll")] else ["run"; "--project"; outputDirectory; "-c"; "Release"]
                let code, output, error = run "dotnet" args
                Assert.That(code, Is.Zero, error)
                Assert.That(output.Trim(), Is.EqualTo("42"))
        finally Directory.Delete(directory, true)

    [<Test>]
    member _.``Automatic configuration is beside the script or in stdin cwd`` () =
        let repo = findRepoRoot ()
        let dir = Path.Combine(Path.GetTempPath(), $"fscript-discovery-{Guid.NewGuid():N}")
        Directory.CreateDirectory(dir) |> ignore
        try
            let manifest = Path.Combine(dir, "fscript.toml")
            File.Copy(validProviderAssemblyPath (), Path.Combine(dir, "provider.dll"))
            File.WriteAllText(manifest, "[runtime]\nextern-assemblies = ['provider.dll']")
            let script = Path.Combine(dir, "main.fss")
            File.WriteAllText(script, "Ext.acceptNode (Ext.node Ext.answer)")
            for cwd, args, input in [repo, [script], None; dir, [], Some "Ext.answer"] do
                let code, output, error = runCli repo cwd args input
                Assert.That(code, Is.Zero, error)
                Assert.That(output.Trim(), Is.EqualTo "42")
            let code, _, error = runCli repo repo ["--no-config"; script] None
            Assert.That(code, Is.EqualTo 2)
            Assert.That(error, Does.Contain "Ext")
            let overrideManifest = Path.Combine(dir, "override.toml")
            File.WriteAllText(overrideManifest, "[runtime]\ndefault-externs = true")
            File.WriteAllText(manifest, "[broken]")
            File.WriteAllText(script, "42")
            let code, output, error = runCli repo repo [script] None
            Assert.That(code, Is.Not.Zero)
            Assert.That(output, Is.Empty)
            Assert.That(error, Does.Contain "broken")
            let code, output, error = runCli repo repo ["-c"; overrideManifest; script] None
            Assert.That(code, Is.Zero, error)
            Assert.That(output.Trim(), Is.EqualTo "42")
            let code, _, error = runCli repo dir ["-c"; overrideManifest; "--no-config"] (Some "42")
            Assert.That(code, Is.Not.Zero)
            Assert.That(error, Does.Contain "cannot be used together")
        finally Directory.Delete(dir, true)

    [<Test>]
    member _.``File discovery ignores parent and working directory manifests`` () =
        let repo = findRepoRoot ()
        let dir = Path.Combine(Path.GetTempPath(), $"fscript-discovery-{Guid.NewGuid():N}")
        let nested = Path.Combine(dir, "scripts")
        Directory.CreateDirectory(nested) |> ignore
        try
            File.WriteAllText(Path.Combine(dir, "fscript.toml"), "[broken]")
            let script = Path.Combine(nested, "main.fss")
            File.WriteAllText(script, "42")
            let code, output, error = runCli repo dir [script] None
            Assert.That(code, Is.Zero, error)
            Assert.That(output.Trim(), Is.EqualTo "42")
        finally Directory.Delete(dir, true)

    [<Test>]
    member _.``Imported modules do not discover their own environments`` () =
        let repo = findRepoRoot ()
        let dir = Path.Combine(Path.GetTempPath(), $"fscript-import-discovery-{Guid.NewGuid():N}")
        let nested = Path.Combine(dir, "module")
        Directory.CreateDirectory(nested) |> ignore
        try
            File.WriteAllText(Path.Combine(nested, "fscript.toml"), "[broken]")
            File.WriteAllText(Path.Combine(nested, "helper.fss"), "let answer = 42")
            let script = Path.Combine(dir, "main.fss")
            File.WriteAllText(script, "import \"module/helper.fss\" as Helper\nHelper.answer")
            let code, output, error = runCli repo repo [script] None
            Assert.That(code, Is.Zero, error)
            Assert.That(output.Trim(), Is.EqualTo "42")
        finally Directory.Delete(dir, true)

    [<Test>]
    member _.``NuGet library namespaces work for files stdin analysis and serialized LIR with trusted bindings`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath,"mode = 'library'\n")
        let repo = findRepoRoot()
        let dir = fixture.Directory
        let script = Path.Combine(dir,"main.fss")
        let source = "import nuget::FScript.Cli.Tests.Fixtures.Valid as Api\n(Api.LibraryItem 42).Value"
        File.WriteAllText(script,source)
        for args,input in [ [script],None; [],Some source ] do
            let code,stdout,error = runCli repo dir args input
            Assert.That(code,Is.Zero,error)
            Assert.That(stdout.Trim(), Is.EqualTo("42"))
        let output = Path.Combine(dir,"ir")
        for args in [ ["analyze";script]; ["compile";script;"--target";"ir";"--output";output] ] do
            let code,_,error = runCli repo dir args None
            Assert.That(code, Is.Zero, error)
        let unwrap = function Ok x -> x | Error errors -> failwithf "%A" errors
        let settings = EnvironmentConfiguration.resolve (Some fixture.ConfigPath) dir dir None false [] |> unwrap
        let env = EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.Native settings |> unwrap
        let prepared = DotNetImports.prepareFileWithLibraries env.Libraries id env.Registration [] dir script
        let links = prepared.Bindings |> List.map (fun b -> b.Function,b.Method)
        let ir = FScript.Compiler.IrArtifact.deserialize (File.ReadAllBytes(Path.Combine(output,"main.fsir"))) |> unwrap
        let execute bindings = FScript.Compiler.LirInterpreter.executeWithDotNetImports { ScriptName=None; Arguments=[] } env.Registration.Permissions bindings ir
        Assert.That((execute []).IsError,Is.True)
        Assert.That((execute links |> unwrap).Value,Is.EqualTo(FScript.Compiler.LirValue.VInt 42L))
        let code,_,error = runCli repo dir ["--no-config";script] None
        Assert.That(code,Is.Not.Zero)
        Assert.That(error,Does.Contain("library"))

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``NuGet nested arrays concrete lists and dictionaries are isolated in compiled scripts`` (target:string) =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath,"mode = 'library'\n")
        let dir = fixture.Directory
        let script = Path.Combine(dir,"main.fss")
        let output = Path.Combine(dir,"output")
        let source = """import nuget::FScript.Cli.Tests.Fixtures.Valid as Api
import dotnet::System.Linq as L
let xs = [1;2]
let changed = L.Enumerable.Sum (Api.NestedCollections.Reverse xs)
let foreign = Api.NestedCollections.Sum (L.Enumerable.Reverse xs)
let overwritten = Api.NestedCollections.Sum xs
let row = [1]
let rows = [row;row]
let arrays = Api.NestedCollections.Rows rows
let groups = Api.NestedCollections.Groups rows
let tables = Api.NestedCollections.Tables { ["z"] = [3]; ["a"] = row }
let nullable = Api.NestedCollections.NullableRows [None;Some ["hi"]]
[changed = 44; foreign = 42; overwritten = 42; xs = [1;2]; arrays = [[42];[1]]; groups = [[1;42];[1]]; rows = [[1];[1]]; List.map Map.values tables = [[[42];[3]]]; nullable = [None;Some ["hi"]]]"""
        File.WriteAllText(script,source)
        let stdout = compiledOutput dir script target output
        Assert.That(stdout.Trim(),Is.EqualTo("[true;true;true;true;true;true;true;true;true]"))

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``NuGet library compilation uses the pinned assembly even when the CLI has another version`` (target:string) =
        use fixture = new NuGetFixture()
        // The CLI uses Newtonsoft.Json internally. Give the fixture a different
        // assembly version and a member absent from the host's copy.
        let assembly = Path.Combine(fixture.Directory,"Newtonsoft.Json.dll")
        do
            use fixtureAssembly = Mono.Cecil.AssemblyDefinition.CreateAssembly(
                Mono.Cecil.AssemblyNameDefinition("Newtonsoft.Json", Version(99,0,0,0)), "Newtonsoft.Json", Mono.Cecil.ModuleKind.Dll)
            let m = fixtureAssembly.MainModule
            let api = Mono.Cecil.TypeDefinition("Newtonsoft.Json","JsonConvert",Mono.Cecil.TypeAttributes.Public,m.TypeSystem.Object)
            let method = Mono.Cecil.MethodDefinition("TestVersion",Mono.Cecil.MethodAttributes.Public ||| Mono.Cecil.MethodAttributes.Static,m.TypeSystem.Int64)
            let il = method.Body.GetILProcessor()
            il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I8,42L)
            il.Emit(Mono.Cecil.Cil.OpCodes.Ret)
            api.Methods.Add(method)
            m.Types.Add(api)
            fixtureAssembly.Write(assembly)
        fixture.AddPackage(fixture.Name,"1.0.0",[|assembly|],"")
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath,"mode = 'library'\n")
        let dir = fixture.Directory
        let script = Path.Combine(dir,"main.fss")
        let output = Path.Combine(dir,"output")
        File.WriteAllText(script,"import nuget::Newtonsoft.Json as Api\nApi.JsonConvert.TestVersion()")
        let stdout = compiledOutput dir script target output
        Assert.That(stdout.Trim(),Is.EqualTo("42"))

    [<Test>]
    member _.``NuGet configuration loads attributed providers in file and stdin modes`` () =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        let repo = findRepoRoot ()
        let script = Path.Combine(fixture.Directory, "main.fss")
        File.WriteAllText(script, "Ext.acceptNode (Ext.node 42)")
        for args, input in [ [script], None; [], Some "Ext.answer" ] do
            let code, output, error = runCli repo fixture.Directory args input
            Assert.That(code, Is.EqualTo 0, error)
            Assert.That(output, Does.Contain("42"))
        fixture.WriteManifest "9.0.0"
        let code, output, error = runCli repo fixture.Directory [script] None
        Assert.That(code, Is.Not.EqualTo 0)
        Assert.That(error, Does.Contain("NuGet").And.Contain(fixture.Name))
        Assert.That(output, Does.Not.Contain("42"))

    [<Test>]
    member _.``Debugger capability probe is standalone and script arguments remain literal`` () =
        let repo = findRepoRoot ()
        let code, output, error = runCli repo repo ["--debug-capabilities"] None
        Assert.That(code,Is.Zero,error)
        Assert.That(output,Does.Contain("\"protocolVersion\":1"))
        let script = Path.Combine(Path.GetTempPath(), $"fscript-debug-args-{Guid.NewGuid():N}.fss")
        try
            File.WriteAllText(script,"Env.Arguments")
            let code, output, error = runCli repo repo [script;"--";"--debug-adapter"] None
            Assert.That(code,Is.Zero,error)
            Assert.That(output.Trim(),Is.EqualTo("[\"--debug-adapter\"]"))
        finally File.Delete script

    [<TestCase(false)>]
    [<TestCase(true)>]
    member _.``Interpreted status is independent of result display`` noResult =
        let root=findRepoRoot ()
        let arguments=if noResult then ["--no-result"] else []
        let code,output,error=runCli root root arguments (Some "Env.setExitCode 7\nEnv.setExitCode 9\nConsole.writeLine \"after\"\n42")
        Assert.That(code,Is.EqualTo(9),error)
        Assert.That(error,Is.Empty)
        Assert.That(output.Replace("\r\n","\n").Trim(),Is.EqualTo(if noResult then "after" else "after\n42"))

    [<TestCase("true", false, false, "after")>]
    [<TestCase("false", false, false, "after\n42")>]
    [<TestCase("true", true, false, "after")>]
    [<TestCase("true", false, true, "after\n42")>]
    member _.``Runtime manifest controls final result display`` (noResult: string, stdin: bool, noConfig: bool, expected: string) =
        let root = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), $"fscript-result-{Guid.NewGuid():N}")
        Directory.CreateDirectory(directory) |> ignore
        try
            let script = Path.Combine(directory, "result.fss")
            let source = "Console.writeLine \"after\"\n42"
            File.WriteAllText(script, source)
            File.WriteAllText(Path.Combine(directory, "fscript.toml"), $"[runtime]\nno-result = {noResult}")
            let flags = if noConfig then ["--no-config"] else []
            let arguments, input = if stdin then flags, Some source else flags @ [script], None
            let code, output, error = runCli root directory arguments input
            Assert.That(code, Is.Zero, error)
            Assert.That(output.Replace("\r\n", "\n").Trim(), Is.EqualTo(expected))
        finally Directory.Delete(directory, true)

    [<TestCase("dotnet",false, false)>]
    [<TestCase("dotnet",true, false)>]
    [<TestCase("csharp",false, false)>]
    [<TestCase("csharp",true, false)>]
    [<TestCase("dotnet",true, true)>]
    [<TestCase("csharp",true, true)>]
    member _.``Compiled status and result policy match scripting`` (target: string,noResult: bool, manifest: bool) =
        let root=findRepoRoot ()
        let directory=Path.Combine(Path.GetTempPath(),"fscript-status-"+Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory(directory) |> ignore
        try
            let script=Path.Combine(directory,"status.fss")
            File.WriteAllText(script,"Env.setExitCode 7\nConsole.writeLine \"after\"\n42")
            let output=Path.Combine(directory,"output")
            if manifest then File.WriteAllText(Path.Combine(directory, "fscript.toml"), "[compile]\nno-result = true")
            let flags=if noResult && not manifest then ["--no-result"] else []
            let code,_,error=runCli root directory (["compile";script;"--target";target;"--output";output] @ flags) None
            Assert.That(code,Is.Zero,error)
            let start=ProcessStartInfo("dotnet",WorkingDirectory=directory,RedirectStandardOutput=true,RedirectStandardError=true)
            let args=if target="dotnet" then [Path.Combine(output,"status.dll")] else ["run";"--project";Path.Combine(output,"Program.csproj")]
            for argument in args do start.ArgumentList.Add(argument)
            use proc=Process.Start(start) |> nonNull
            let stdout=proc.StandardOutput.ReadToEndAsync()
            let stderr=proc.StandardError.ReadToEndAsync()
            Assert.That(proc.WaitForExit(60000),Is.True)
            Assert.That(proc.ExitCode,Is.EqualTo(7),stderr.Result)
            Assert.That(stdout.Result.Replace("\r\n","\n").Trim(),Is.EqualTo(if noResult then "after" else "after\n42"))
        finally Directory.Delete(directory,true)

    [<Test>]
    member _.``Quiet display does not suppress failure or replace failure with selected status`` () =
        let root=findRepoRoot ()
        let code,output,error=runCli root root ["--no-result"] (Some "Env.setExitCode 7\nraise \"boom\"")
        Assert.That(code,Is.EqualTo(3))
        Assert.That(output,Is.Empty)
        Assert.That(error,Does.Contain("boom"))

    [<Test>]
    member _.``No-result is a build option and is not accepted for IR artifacts`` () =
        let root=findRepoRoot ()
        let output=Path.Combine(Path.GetTempPath(),"fscript-no-result-ir-"+Guid.NewGuid().ToString("N"))
        let code,_,error=runCli root root ["compile";Path.Combine(root,"samples","hello.fss");"--target";"ir";"--no-result";"--output";output] None
        Assert.That(code,Is.EqualTo(1),error)
        Assert.That(Directory.Exists output,Is.False)

    [<Test>]
    member _.``Analyze reports sharing without executing script effects`` () =
        let repo = findRepoRoot ()
        let script = Path.Combine(Path.GetTempPath(), $"fscript-analysis-{Guid.NewGuid():N}.fss")
        try
            File.WriteAllText(script, "Console.writeLine \"DO-NOT-EXECUTE\"\nlet node = Ext.node 1\nlet first = Task.spawn (fun () -> Ext.acceptNode node)\nlet second = Task.spawn (fun () -> Ext.acceptNode node)\nTask.await first + Task.await second")
            let code, output, error = runCli repo repo ["analyze"; script; "--no-config"; "--extern-assembly"; validProviderAssemblyPath ()] None
            Assert.That(code, Is.Zero, error)
            Assert.That(output, Is.Empty)
            Assert.That(error, Does.Contain("warning FST1001"))
            Assert.That(error, Does.Contain("Related task access or capture"))
            Assert.That(error, Does.Contain(script))
        finally File.Delete script

    [<Test>]
    member _.``Compilation keeps task sharing analysis as a separate command`` () =
        let repo = findRepoRoot ()
        let directory = Path.Combine(Path.GetTempPath(), $"fscript-analysis-compile-{Guid.NewGuid():N}")
        Directory.CreateDirectory directory |> ignore
        let script = Path.Combine(directory, "main.fss")
        try
            File.WriteAllText(script, "let first = Task.spawn (fun () -> Console.writeLine \"one\")\nlet second = Task.spawn (fun () -> Console.writeLine \"two\")\nTask.await first\nTask.await second")
            let args = ["compile"; script; "--target"; "ir"; "--output"; directory; "--no-config"]
            let code, _, error = runCli repo repo args None
            Assert.That(code, Is.Zero, error)
            Assert.That(error, Does.Not.Contain("FST1002"))
            let code, _, error = runCli repo repo (args @ ["--analyze-task-sharing"]) None
            Assert.That(code, Is.Not.Zero)
            Assert.That(error, Does.Contain("fscript analyze"))
        finally Directory.Delete(directory, true)

    [<Test>]
    member _.``Analyze rejects invalid scripts without execution`` () =
        let repo = findRepoRoot ()
        let script = Path.Combine(Path.GetTempPath(), $"fscript-analysis-invalid-{Guid.NewGuid():N}.fss")
        try
            File.WriteAllText(script, "let value = missingName")
            let code, output, error = runCli repo repo ["analyze"; script; "--no-config"] None
            Assert.That(code, Is.Not.Zero)
            Assert.That(output, Is.Empty)
            Assert.That(error, Does.Contain("missingName"))
        finally File.Delete script

    [<Test>]
    member _.``Analyze accepts concurrent built in console calls without running them`` () =
        let repo = findRepoRoot ()
        let script = Path.Combine(Path.GetTempPath(), $"fscript-analysis-console-{Guid.NewGuid():N}.fss")
        try
            File.WriteAllText(script, "let first = Task.spawn (fun () -> Console.writeLine \"one\")\nlet second = Task.spawn (fun () -> Console.writeLine \"two\")\nTask.await first\nTask.await second")
            let code, output, error = runCli repo repo ["analyze"; script; "--no-config"] None
            Assert.That(code, Is.Zero, error)
            Assert.That(output, Is.Empty)
            Assert.That(error, Is.Empty)
        finally File.Delete script

    [<TestCase("batch-pricing.fss", "([12;3;10], [228;87;190], 505)")>]
    [<TestCase("patterns-and-collections.fss", "scores without b = map { \"a\" => 1 }")>]
    member _.``Tutorial samples produce their documented results`` (name: string, expected: string) =
        let repo = findRepoRoot ()
        let script = Path.Combine(repo, "samples", name)
        let arguments = if name = "batch-pricing.fss" then ["--no-config"; "--no-default-externs"; script] else ["--no-result"; script]
        let code, output, error = runCli repo repo arguments None
        Assert.That(code, Is.Zero, error)
        Assert.That(output.Trim().Split('\n') |> Array.last, Is.EqualTo(expected))

    [<TestCase("unsafe-shared.fss", true, true)>]
    [<TestCase("hidden-state.fss", false, true)>]
    [<TestCase("ordered.fss", false, false)>]
    [<TestCase("thread-safe.fss", false, false)>]
    member _.``Task sharing samples report their documented diagnostics`` (name: string, instanceWarning: bool, functionWarning: bool) =
        let repo = findRepoRoot ()
        let script = Path.Combine(repo, "samples", "task-sharing", name)
        let code, output, error = runCli repo repo ["analyze"; script] None
        Assert.That(code, Is.Zero, error)
        Assert.That(output, Is.Empty)
        Assert.That(error.Contains("FST1001"), Is.EqualTo(instanceWarning), error)
        Assert.That(error.Contains("FST1002"), Is.EqualTo(functionWarning), error)
        if not instanceWarning && not functionWarning then Assert.That(error, Is.Empty)

    [<TestCase("ordered.fss")>]
    [<TestCase("thread-safe.fss")>]
    member _.``Safe task sharing samples execute their effects`` (name: string) =
        let repo = findRepoRoot ()
        let script = Path.Combine(repo, "samples", "task-sharing", name)
        let arguments = if name = "thread-safe.fss" then ["--no-result"; script] else [script]
        let code, output, error = runCli repo repo arguments None
        Assert.That(code, Is.Zero, error)
        Assert.That(error, Is.Empty)
        if name = "ordered.fss" then Assert.That(output.Trim(), Is.EqualTo("(1, 2)"))
        else Assert.That((output.Trim() = "(1, 2)" || output.Trim() = "(2, 1)"), Is.True, output)


    [<TestCase("Console.writeLine \"blocked\"", "Console")>]
    [<TestCase("Task.fromResult 42", "Task")>]
    [<TestCase("Process.exec \"missing\" [] Process.defaults", "Process")>]
    [<TestCase("Http.get \"http://127.0.0.1\" Http.defaults", "Http")>]
    member _.``CLI permission defaults deny effects`` (source: string, name: string) =
        let repo = findRepoRoot ()
        let code, _, error = runCliRaw repo repo ["--no-config"] (Some source)
        Assert.That(code, Is.EqualTo(2), error)
        Assert.That(error, Does.Contain(name))

    [<TestCase("IO", "Console.writeLine \"allowed\"", 0)>]
    [<TestCase("threading", "Task.fromResult 42 |> Task.await", 0)>]
    [<TestCase("io, THREADING", "Console.writeLine (Int.toString (Task.fromResult 42 |> Task.await))", 0)>]
    [<TestCase("IO", "Console.readLine ()", 2)>]
    [<TestCase("Interactive", "Console.readLine ()", 2)>]
    [<TestCase("IO,Interactive", "Console.readLine ()", 0)>]
    [<TestCase("None", "42", 0)>]
    [<TestCase("IO", "Task.fromResult 42", 2)>]
    [<TestCase("IO,", "42", 1)>]
    [<TestCase("None,IO", "42", 1)>]
    [<TestCase("Unknown", "42", 1)>]
    [<TestCase("network", "Http.get \"file:///tmp/test\" Http.defaults |> ignore", 0)>]
    [<TestCase("IO", "Http.get \"file:///tmp/test\" Http.defaults |> ignore", 2)>]
    [<TestCase("Network", "Http.get \"file:///tmp/test\" Http.defaults |> Task.await", 2)>]
    [<TestCase("Network,Threading", "Http.get \"file:///tmp/test\" Http.defaults |> Task.await", 0)>]
    member _.``CLI selects and validates explicit permissions`` (permissions: string, source: string, expected: int) =
        let repo = findRepoRoot ()
        let code, _, error = runCliRaw repo repo ["--no-config"; "--permissions"; permissions] (Some source)
        Assert.That(code, Is.EqualTo(expected), error)

    [<Test>]
    member _.``Manifest grants CLI effects and explicit CLI selection replaces them`` () =
        let repo = findRepoRoot ()
        use folder = new PermissionDirectory("fscript-permissions-")
        let manifest = Path.Combine(folder.FullName, "fscript.toml")
        let script = Path.Combine(folder.FullName, "main.fss")
        File.WriteAllText(manifest, "[runtime]\npermissions = ['IO']")
        File.WriteAllText(script, "Console.writeLine \"allowed\"")
        for arguments in [[script]; []] do
            let stdin = if arguments.IsEmpty then Some "Console.writeLine \"allowed\"" else None
            let code, output, error = runCliRaw repo folder.FullName arguments stdin
            Assert.That(code, Is.Zero, error)
            Assert.That(output, Does.Contain("allowed"))
        for arguments in [["--permissions"; "None"; script]; ["--no-config"; script]] do
            let code, _, error = runCliRaw repo folder.FullName arguments None
            Assert.That(code, Is.EqualTo(2), error)
        File.WriteAllText(manifest, "[runtime]\npermissions = []")
        let code, _, error = runCliRaw repo folder.FullName ["--permissions"; "IO"; script] None
        Assert.That(code, Is.Zero, error)
        let code, _, error = runCliRaw repo folder.FullName ["analyze"; script] None
        Assert.That(code, Is.Not.Zero, error)
        let code, _, error = runCliRaw repo folder.FullName ["analyze"; "--permissions"; "IO"; script] None
        Assert.That(code, Is.Zero, error)

    [<Test>]
    member _.``Denied Native prevents provider registration before execution`` () =
        let repo = findRepoRoot ()
        use folder = new PermissionDirectory("fscript-native-permission-")
        File.WriteAllText(Path.Combine(folder.FullName, "provider-registration.requested"), "")
        let code, _, error = runCliRaw repo folder.FullName ["--no-config"; "--extern-assembly"; validProviderAssemblyPath ()] (Some "42")
        Assert.That(code, Is.Not.Zero)
        Assert.That(error, Does.Contain("Native"))
        Assert.That(File.Exists(Path.Combine(folder.FullName, "provider-registration.executed")), Is.False)
        let code, _, error = runCliRaw repo folder.FullName ["--no-config"; "--permissions"; "Unknown"; "--extern-assembly"; validProviderAssemblyPath ()] (Some "42")
        Assert.That(code, Is.Not.Zero)
        Assert.That(error, Does.Contain("Unknown permission"))
        Assert.That(File.Exists(Path.Combine(folder.FullName, "provider-registration.executed")), Is.False)
        let code, _, error = runCliRaw repo folder.FullName ["--no-config"; "--permissions"; "Native"; "--extern-assembly"; validProviderAssemblyPath ()] (Some "42")
        Assert.That(code, Is.Zero, error)
        Assert.That(File.Exists(Path.Combine(folder.FullName, "provider-registration.executed")), Is.True)

    [<Test>]
    member _.``Compilation ignores manifest permissions and rejects execution permission flags`` () =
        let repo = findRepoRoot ()
        use folder = new PermissionDirectory("fscript-compiled-permissions-")
        let script = Path.Combine(folder.FullName, "main.fss")
        File.WriteAllText(script, "Console.writeLine \"compiled\"\nTask.fromResult 42 |> Task.await")
        File.WriteAllText(Path.Combine(folder.FullName, "fscript.toml"), "[runtime]\npermissions = []")
        let output = Path.Combine(folder.FullName, "output")
        let code, _, error = runCliRaw repo repo ["compile"; script; "--output"; output] None
        Assert.That(code, Is.Zero, error)
        let psi = ProcessStartInfo("dotnet", RedirectStandardOutput=true, RedirectStandardError=true, UseShellExecute=false)
        psi.ArgumentList.Add(Path.Combine(output, "main.dll"))
        use processHandle = new Process(StartInfo=psi)
        processHandle.Start() |> ignore
        let stdout = processHandle.StandardOutput.ReadToEnd()
        let stderr = processHandle.StandardError.ReadToEnd()
        processHandle.WaitForExit()
        Assert.That(processHandle.ExitCode, Is.Zero, stderr)
        Assert.That(stdout, Does.Contain("compiled").And.Contain("42"))
        let code, _, error = runCliRaw repo repo ["compile"; script; "--permissions"; "All"] None
        Assert.That(code, Is.Not.Zero)
        Assert.That(error, Does.Contain("not compilation"))

    [<Test>]
    member _.``Direct overload errors have the same location in scripts and compilation`` () =
        let repo = findRepoRoot()
        use temp = new PermissionDirectory("fscript-overload-")
        let script = Path.Combine(temp.FullName, "bad.fss")
        File.WriteAllText(script, "import dotnet::System as Bcl\nBcl.Math.Abs \"42\"")
        for args in [["--permissions"; "Native"; script]; ["compile"; script; "--target"; "ir"]] do
            let status, _, error = runCliRaw repo temp.FullName args None
            Assert.That(status, Is.EqualTo(2), error)
            Assert.That(error, Does.Contain("bad.fss:2:14").And.Contain("Argument 1").And.Contain("got string"))

    [<Test>]
    member _.``Direct BCL calls require Native in scripts and publish standalone with AOT`` () =
        let repo = findRepoRoot()
        use temp = new PermissionDirectory("fscript-bcl-")
        let root = temp.FullName
        let script = Path.Combine(root, "bcl.fss")
        let source = """import dotnet::System as Bcl
import dotnet::System.Linq as Linq
import dotnet::System.Drawing as Drawing
import dotnet::System.Net as Net
import dotnet::System.Text.Json as Json
import dotnet::System.Text as Text
import dotnet::System.Globalization as Culture
import dotnet::System.Text.RegularExpressions as Rx
import dotnet::System.IO as IO
import dotnet::System.Net.Http as Http
import dotnet::System.Collections.Generic as Generic
let request = Http.HttpRequestMessage Http.HttpMethod.Get "https://example.com"
let content = Http.StringContent "hello"
let matches = Rx.Regex.Matches "a1b2" "[0-9]"
let bySize = Linq.Enumerable.ToDictionary ["bb";"a"] String.length
let collections = (request.Method.Method, List.length matches, Generic.CollectionExtensions.GetValueOrDefault bySize 2 "missing")
content.Dispose()
request.Dispose()
let scoped (stream: IO.MemoryStream) =
    let doc = Json.JsonDocument.Parse "42"
    let result = (stream.CanRead, doc.RootElement.GetInt32())
    doc.Dispose()
    stream.Dispose()
    result
let owned = IO.MemoryStream()
let during = scoped owned
let manual = IO.MemoryStream()
Bcl.IDisposable.Dispose manual
let resources = (during, owned.CanRead, manual.CanRead)
let factor = 2
let doubled = Linq.Enumerable.Select [1;2] (fun n -> n * factor)
let replaced = Rx.Regex.Replace "ab" "." (fun m -> $"[{m.Value}]")
let partsFromText = " a,b ".Split "," (options: Bcl.StringSplitOptions.TrimEntries)
let primitives = (partsFromText, (42).ToString "X", (1.5).CompareTo 1.0, true.ToString())
let callbacks = (doubled, replaced)
let dateFromText = Bcl.DateTime.ParseExact "20261225" (provider: Culture.CultureInfo.InvariantCulture) (format: "yyyyMMdd")
let bytes = Text.Encoding.UTF8.GetBytes "A"
let pathIsAbsolute = IO.Path.IsPathFullyQualified "notes.txt"
let empty: string list = Linq.Enumerable.Empty()
let generic = Linq.Enumerable.Concat empty (Linq.Enumerable.Distinct ["a";"a";"b"])
let scale (x: int) (factor: int = 2) = x * factor
let answer = Json.JsonElement.Parse "21"
let computed = answer.GetInt32() |> scale (factor: 2)
let (parsed, number) = Bcl.Int32.TryParse (s: "42")
let (valid, address) = Net.IPAddress.TryParse "bad"
let parts = (Bcl.DateOnly 2026 12 25).Deconstruct()
let outputs = (parsed, number, valid, address, parts, (if pathIsAbsolute then 0 else computed), scale 2 (factor: 3), dateFromText.Year, bytes, List.length generic, callbacks, primitives, resources, collections)
let (accepted, url) = Bcl.Uri.TryCreate "https://example.com" Bcl.UriKind.Absolute
let options = Bcl.StringSplitOptions.TrimEntries ||| Bcl.StringSplitOptions.RemoveEmptyEntries
let enums = (accepted, (options &&& ~Bcl.StringSplitOptions.RemoveEmptyEntries).has Bcl.StringSplitOptions.TrimEntries, (Bcl.DateTime 2026 12 25).DayOfWeek)
let builder = Bcl.UriBuilder "https://example.com"
let changed = { builder with Port = 8080; Path = "/native" }
let point = Drawing.Point 1 2
let moved = { point with X = 9 }
let date = Bcl.DateTime 2026 (day: 25) (month: 12)
let next = date.AddDays (value: 1.0)
let encoded = Bcl.Convert.ToBase64String (Linq.Enumerable.Range 1 4)
let largest = Linq.Enumerable.Max [Some 3; None; Some 7]
let args = Bcl.Environment.GetCommandLineArgs()
let suffix = args |> List.rev |> List.tryHead |> Option.defaultValue "missing"
let n = Bcl.Math.Abs (List.length Env.Arguments)
(Bcl.String.Join "-" ["hello"; suffix], changed.Uri.AbsoluteUri, builder.Port, point.X, moved.X, next.Day, outputs, enums, encoded, largest, Bcl.MathF.Sqrt 16.0, n)"""
        File.WriteAllText(script, source)
        let denied, _, reason = runCliRaw repo root [script] None
        Assert.That(denied, Is.Not.Zero)
        Assert.That(reason, Does.Contain("Native"))
        let code, text, error = runCliRaw repo root ["--permissions"; "Native"; script; "--"; "test"] None
        Assert.That(code, Is.Zero, error)
        Assert.That(text, Does.Contain("hello-test"))
        let output = Path.Combine(root, "compiled")
        let status, _, diagnostics = runCliRaw repo root ["compile"; script; "--target"; "dotnet"; "--aot"; "--output"; output] None
        Assert.That(status, Is.Zero, diagnostics)
        let executable = Directory.GetFiles(output) |> Array.exactlyOne
        let start = ProcessStartInfo(executable, WorkingDirectory=root, RedirectStandardOutput=true, UseShellExecute=false)
        start.ArgumentList.Add("standalone")
        use proc = Process.Start(start) |> nonNull
        let text = proc.StandardOutput.ReadToEnd()
        proc.WaitForExit()
        Assert.That(proc.ExitCode, Is.Zero)
        Assert.That(text, Does.Contain("https://example.com:8080/native").And.Contain("8080, 1, 9, 26"))
        Assert.That(text, Does.Contain("(true, 42, false, None, (2026, 12, 25), 42, 6, 2026, [65], 2, ([2;4], \"[a][b]\"),"))
        Assert.That(text, Does.Contain("([\"a\";\"b\"], \"2A\", 1, \"True\")"))
        Assert.That(text, Does.Contain("((true, 42), false, false)"))
        Assert.That(text, Does.Contain("""("GET", 2, "bb")"""))
        Assert.That(text, Does.Contain("(true, true, Friday)"))
        Assert.That(text, Does.Contain("hello-standalone").And.Contain("AQIDBA==").And.Contain("Some 7, 4, 1)"))

    [<Test>]
    member _.``REPL blocks resolve imports as one submission and recover after errors``() =
        let unwrap = function Ok x -> x | Error message -> failwithf "%A" message
        let dir = findRepoRoot()
        let settings = EnvironmentConfiguration.resolve None dir dir None true [] |> unwrap
        let loaded = EnvironmentLoader.loadWithInfoAndPermissions FScript.Language.HostPermissions.Native settings |> unwrap
        let source = """#begin
import dotnet::System as Bcl
let parse text =
    match Bcl.Int32.TryParse text with
    | (true, n) -> n
    | (false, _) -> 0


parse "42"
#end
import dotnet::System.IO as Bcl
parse "17"
"""
        use input = new StringReader(source)
        use output = new StringWriter()
        use errors = new StringWriter()
        Assert.That(Program.runReplSession input output errors true loaded, Is.EqualTo 0)
        Assert.That(output.ToString(), Does.Contain("42" + Environment.NewLine))
        Assert.That(output.ToString(), Does.Contain("17" + Environment.NewLine))
        Assert.That(errors.ToString(), Does.Contain("Duplicate import alias"))

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``Generic NuGet classes and interface indexers compile with concrete arguments`` (target:string) =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath,"mode = 'library'\n")
        let dir = fixture.Directory
        let script = Path.Combine(dir,"main.fss")
        let source = """import nuget::FScript.Cli.Tests.Fixtures.Valid as Api
let resource = Api.ExplicitResource 40
let changed = { resource with Value = 41 }
let number = changed.Read 1
let indexed = resource[2]
let shared = Api.IAlternate.Shared resource
resource.Dispose()
let slot: Api.Slot<int> = Api.Slot<int> 10
let view: Api.IReadSlot<int> = Api.Slots.View slot
let before = slot[0]
let updated = { slot with Value = 42 }
let text = Api.Slots.StringSlot "abc"
(before, slot["first"], view[0], Api.Slots.Read slot, updated.Echo "ok", text.Value, number, indexed, shared, resource.Closed)
"""
        File.WriteAllText(script,source)
        let stdout = compiledOutput dir script target (Path.Combine(dir,"output"))
        Assert.That(stdout.Trim(), Is.EqualTo("""(10, 42, 42, 42, "ok", "abc", 42, 43, -41, true)"""))

    [<TestCase("dotnet")>]
    [<TestCase("csharp")>]
    member _.``Compiled read-only span pairs use exact inputs and list slices`` (target:string) =
        use fixture = new NuGetFixture()
        fixture.AddProvider "1.0.0"
        fixture.WriteManifest "1.0.0"
        File.AppendAllText(fixture.ConfigPath,"mode = 'library'\n")
        let dir = fixture.Directory
        let script = Path.Combine(dir,"main.fss")
        let source = """import nuget::FScript.Cli.Tests.Fixtures.Valid as Api
let probe = Api.SpanProbe()
let values = List.tail [99; 40; 2]
let sum = Api.SpanProbe.Sum
(sum values, sum [], Api.SpanProbe.Text "", Api.SpanProbe.First values, probe.Combine (values: [40]) (text: "ok"), Api.SpanProbe.Output values, Api.SpanProbe.Renamed values, Api.SpanProbe.Nullable None, Api.SpanProbe.Ambiguous "x" "y", Api.SpanProbe.Mutable values)
"""
        File.WriteAllText(script,source)
        let stdout = compiledOutput dir script target (Path.Combine(dir,"output"))
        Assert.That(stdout.Trim(), Is.EqualTo("(42, 0, 0, 40, 42, 2, 1, 3, 6, 9)"))
