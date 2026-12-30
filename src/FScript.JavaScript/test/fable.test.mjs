import test from "node:test";
import assert from "node:assert/strict";
import {
  T,
  extern,
  run,
  load,
  invoke,
  listFunctions,
  listExports,
  inspectExports,
  listValues,
  getValue,
  parse,
  infer,
  evaluate,
  formatValue,
  fromJs,
  toJs,
  createSession,
  resetSession,
  submit
} from "../dist/Library.js";

test("run returns tagged primitive values", () => {
  const result = run("let x = 41\nx + 1");
  assert.equal(result.kind, "int");
  assert.equal(result.value, 42n);
});

test("list indexes retain first-seen key order and stable ties", () => {
  const values = run(`let xs = [3; 2; 1; 4]
let key x = x % 2
(List.distinctBy key xs, List.groupBy key xs, List.sortWith (fun a b -> key a - key b) xs)`);
  assert.equal(formatValue(values), "([3;2], [(1, [3;1]);(0, [2;4])], [2;4;3;1])");
  assert.equal(run("List.length (List.distinct (List.init 12000 (fun i -> i)))").value, 12000n);
});

test("sandbox Values demo runs collection callbacks in programs and sessions", () => {
  const source = `let add x y = x + y
let numbers = [1; 2; 3; 4]
let total = List.fold add 0 numbers
total`;
  assert.deepEqual(run(source), { kind: "int", value: 10n });
  const session = createSession();
  assert.equal(submit(session, source).value.value, 10n);
  assert.equal(submit(session, "List.fold add total numbers").value.value, 20n);
});

test("resumable built-ins preserve callbacks across the JavaScript registry", () => {
  const cases = [
    ["List.map (fun x -> x + 1) [1; 2]", "[2;3]"],
    ["List.filter (fun x -> x > 1) [1; 2; 3]", "[2;3]"],
    ["List.fold (fun acc x -> acc + x) 7 []", "7"],
    ["Option.map (fun x -> x + 1) (Some 41)", "Some 42"],
    ["Option.defaultWith (fun () -> 42) None", "42"],
    ['Map.fold (fun acc key value -> acc + value) 0 { ["a"] = 1; ["b"] = 2 }', "3"],
    ["List.fold (fun acc x -> acc + List.fold (fun sum y -> sum + y) 0 x) 0 [[1; 2]; [3; 4]]", "10"],
  ];
  for (const [source, expected] of cases) {
    assert.equal(formatValue(run(source)), expected, source);
  }
});

test("String.replace always returns, including empty search strings", () => {
  for (const [search, replacement, source, expected] of [
    ["", "x", "abc", "abc"],
    ["", "x", "", ""],
    ["a", "", "banana", "bnn"],
    ["aa", "b", "aaaa", "bb"]
  ]) {
    const args = [search, replacement, source].map(value => JSON.stringify(value)).join(" ");
    assert.equal(run(`String.replace ${args}`).value, expected);
  }
});

test("map keys round-trip through tagged JavaScript values", () => {
  const value = run("type Color = | Red | Blue\n{ [Red] = 1; [Blue] = 2 }");
  assert.equal(value.kind, "map");
  assert.deepEqual(value.entries.map(entry => entry.key.caseName).sort(), ["Blue", "Red"]);
  assert.deepEqual(toJs(fromJs(value)), value);
  const boolMap = run("{ [true] = 3 }");
  assert.deepEqual(toJs(fromJs(boolMap)), boolMap);
});

test("load and invoke exported functions repeatedly", () => {
  const script = "[<export>] let add x y = x + y\n[<export>] let answer = 42";
  const loaded = load(script);
  assert.deepEqual(listFunctions(loaded), ["add"]);
  assert.deepEqual(listValues(loaded), ["answer"]);
  assert.equal(getValue(loaded, "answer").value, 42n);
  assert.equal(invoke(loaded, "add", [1, 2]).value, 3n);
  assert.equal(invoke(loaded, "add", [10n, 20n]).value, 30n);
});

test("virtual imports resolve from an in-memory source map", () => {
  const loaded = load("import \"shared.fss\" as Shared\n[<export>] let value = Shared.inc 41", {
    rootDirectory: "/",
    entryFile: "/main.fss",
    sources: {
      "/shared.fss": "let inc x = x + 1"
    }
  });
  assert.equal(getValue(loaded, "value").value, 42n);
});

test("parse, infer, and evaluate handles compose", () => {
  const program = parse("let x = 20\nx + 22");
  const typed = infer(program);
  const result = evaluate(typed);
  assert.equal(result.kind, "int");
  assert.equal(result.value, 42n);
  assert.equal(formatValue(result), "42");
});

test("session submissions retain declarations", () => {
  const session = createSession();
  const first = submit(session, "let add x y = x + y");
  assert.equal(first.hasValue, false);
  assert.equal(first.retainedCount, 1);
  const second = submit(session, "add 20 22");
  assert.equal(second.hasValue, true);
  assert.equal(second.value.value, 42n);
  resetSession(session);
  assert.throws(() => submit(session, "add 1 2"), error => {
    assert.equal(error.kind, "fscript-error");
    assert.equal(error.phase, "type");
    return true;
  });
});

test("numeric constraints persist across session applications", () => {
  const session = createSession();
  submit(session, "let add x y = x + y");
  assert.equal(submit(session, "add 1 2").value.value, 3n);
  assert.equal(submit(session, "add 1.5 2.6").value.value, 4.1);
  for (const call of ['add "toto" "titi"', "add true false", "add 1 2.6"]) {
    assert.throws(() => submit(session, call), error => {
      assert.equal(error.phase, "type");
      return true;
    });
  }
  assert.equal(submit(session, "add 3 4").value.value, 7n);
});

test("errors are structured and span-aware", () => {
  assert.throws(
    () => run("let = 1"),
    error => {
      assert.equal(error.kind, "fscript-error");
      assert.equal(error.phase, "parse");
      assert.equal(typeof error.message, "string");
      assert.equal(error.span.start.line, 1);
      return true;
    }
  );
});

test("JavaScript externs round-trip typed arguments and results", () => {
  const shout = extern({
    name: "Host.shout",
    arity: 1,
    scheme: T.scheme(T.func(T.string, T.string)),
    invoke(args) {
      assert.deepEqual(args, [{ kind: "string", value: "fable" }]);
      return { kind: "string", value: `${args[0].value}!` };
    }
  });
  const result = run("Host.shout \"fable\"", { externs: [shout] });
  assert.deepEqual(result, { kind: "string", value: "fable!" });
});


test("postfix map annotations preserve numeric key inference", () => {
  assert.equal(run('let get (m: string map[int]) = m[0]\nget { [0] = "ok" }').value.value, "ok");
  const result = run('let make k = { [k + k] = "ok" }\nmake 2');
  assert.deepEqual(result.entries[0].key, { kind: "int", value: 4n });
  assert.throws(() => run('let make k = { [k + k] = "ok" }\nmake 2.5'), error => error.phase === "type");
});


test("export attributes preserve ordinary identifiers named export", () => {
  const loaded = load("let export = 40\n[<export>] let answer = export + 2\n[<export>] let export export = export");
  assert.equal(getValue(loaded, "answer").value, 42n);
  assert.equal(invoke(loaded, "export", [7]).value, 7n);
  assert.throws(() => run("let outer =\n  [<export>] let answer = 42\n  answer\nouter"), error => error.phase === "parse");
});

test("export attributes reject duplicate declarations and unsupported targets", () => {
  for (const source of [
    '[<export>] [<export>] let answer = 42',
    '[<export>] type Answer = { Value: int }',
    '[<export>] let (left, right) = (1, 2)'
  ]) {
    assert.throws(() => load(source), error => error.phase === "parse");
  }
});

test("JavaScript ignores exit status and preserves the returned value", () => {
  assert.equal(run("Env.setExitCode 7\n42").value, 42n);
  assert.equal(run("Env.setExitCode 256\n42").value, 42n);
  assert.equal(run("Env.setExitCode (0-1)\n42").value, 42n);
  const loaded = load("[<export>] let configure code =\n    Env.setExitCode code\n    code+1\n42");
  assert.equal(invoke(loaded, "configure", [7]).value, 8n);
});

test("generic declarations and explicit type arguments evaluate through Fable", () => {
  const source = `type Box<'a> = { Item: 'a }
type Result<'a, 'err> = | Success of 'a | Failure of 'err
let wrap<'a> (value: 'a) : Box<'a> = { Item = value }
let getOr (fallback: 'a) (value: Result<Box<'a>, 'err>) : 'a =
    match value with
    | Success box -> box.Item
    | Failure _ -> fallback
getOr 0 (Success (wrap<int> 42))`;
  assert.deepEqual(run(source), { kind: "int", value: 42n });
  assert.throws(() => run("let f (value: list<int>) = value"), /Built-in type/);
});

test("virtual imports and host calls retain applied script types", () => {
  const loaded = load(`import "shared.fss" as Shared
[<export>] let make () = Shared.wrap<int> 42
[<export>] let unwrap (value: Shared.Box<int>) = value.Item`, {
    rootDirectory: "/",
    entryFile: "/main.fss",
    sources: {
      "/shared.fss": "type Box<'a> = { Item: 'a }\nlet wrap<'a> (value: 'a) : Box<'a> = { Item = value }",
    },
  });
  const result = invoke(loaded, "make", [{ kind: "unit" }]);
  assert.deepEqual(invoke(loaded, "unwrap", [result]), { kind: "int", value: 42n });
  assert.throws(() => invoke(loaded, "unwrap", [{
    kind: "record", fields: { Item: { kind: "string", value: "wrong type" } },
  }]), /does not match/);
});

test("static export metadata can be inspected without executing the script", () => {
  const source = `type Policy = Never | Remote
 type Flag = Dispatch | Cache of Policy
 [<export([Dispatch; Cache Never])>]
 let dispatch context = context
 raise "must not execute"`.replace(/^ /gm, "");
  const exports = inspectExports(source);
  assert.equal(exports.length, 1);
  assert.equal(exports[0].name, "dispatch");
  assert.deepEqual(exports[0].signature.parameterNames, ["context"]);
  assert.equal(exports[0].metadataType, "Flag list");
  assert.equal(exports[0].metadata.kind, "list");
  const loaded = load('[<export("hello")>] let run x = x\n42');
  assert.deepEqual(listExports(loaded)[0].metadata, {kind: "string", value: "hello"});
  assert.throws(() => inspectExports('[<export(getFlags ())>] let run x = x'));
});

test("bounded integers preserve their signed limits and check generic operations", () => {
  const byte = "type byte = 0..255\nlet add x y = x + y\nlet x: byte = 255\n";
  assert.deepEqual(run(byte + "add x 0"), { kind: "int", value: 255n });
  assert.throws(() => run(byte + "add x 1"), /outside byte/);
  assert.throws(() => run(byte + "add x 256"), /outside byte/);
  assert.deepEqual(run(byte + "Int.tryConvert<0..15> x"), { kind: "option", value: null });
  const min = "let n: -9223372036854775808..9223372036854775807 = -9223372036854775808\n";
  assert.equal(run(min + "n").value, -9223372036854775808n);
  assert.throws(() => run(min + "n - 1"), /outside/);
});

test("exported bounded parameters validate incoming JavaScript integers", () => {
  const script = load("type byte = 0..255\n[<export>] let echo (n: byte) = n");
  assert.equal(invoke(script, "echo", [255n]).value, 255n);
  assert.throws(() => invoke(script, "echo", [256n]), /byte/);
});

test("single-case parameters unwrap values in named functions and lambdas", () => {
  const result = run(`type Distance = Distance of float
let double (Distance x) = Distance (x * 2.0)
let unwrap = fun (Distance x) -> x
unwrap (double (Distance 3.0))`);
  assert.equal(result.kind, "float");
  assert.equal(result.value, 6);
});

test("dot-only extensions retain receivers across submissions", () => {
  const session = createSession();
  submit(session, "type Distance = Distance of float");
  submit(session, "let scale (this Distance x) k = Distance (x * k)");
  submit(session, "let value (this Distance x) = x");
  submit(session, "let times = (Distance 2.0).scale");
  assert.equal(submit(session, "(times 3.0).value()").value.value, 6);
  assert.throws(() => submit(session, "scale (Distance 2.0) 3.0"));
});

test("list lookups share sparse checkpoints and keep tails independent", () => {
  const values = run(`let xs = [0..500]
let item i = List.tryItem i xs |> Option.defaultValue (-1)
let ys = List.tail xs
[item 90; item 75; item 400; xs[64] |> Option.defaultValue (-1); item 501; item 4294967296; List.length xs; List.length ys; ys[64] |> Option.defaultValue (-1)]`);
  assert.equal(formatValue(values), "[90;75;400;64;-1;-1;501;500;65]");
});

test("direct .NET imports require a capable host", () => {
  assert.throws(() => run("import dotnet::System as Bcl\nBcl.Math.Abs 1"), /\.NET imports/);
  assert.equal(formatValue(run("let dotnet = 1\ndotnet :: [2]")), "[1;2]");
});

test("bitwise operators preserve signed 64-bit values and precedence", () => {
  assert.equal(run("~0").value, -1n);
  assert.equal(run("~9223372036854775807").value, -9223372036854775808n);
  assert.equal(run("let mask x y = x &&& ~y\nmask 4294967303 3").value, 4294967300n);
  assert.equal(run("1 ||| 6 ^^^ 2 &&& 3 = 5").value, true);
  assert.throws(() => run("true ||| false"));
});

test("match folds constant patterns and rejects runtime operands", () => {
  const result = run(`match Some 42 with
    | Some (21 + 21) -> true
    | _ -> false`);
  assert.equal(result.value, true);
  assert.throws(() => run("match 2 with | 1 + x -> true | _ -> false"));
});

test("mutually recursive records and unions retain generic arguments", () => {
  const source = `type rec Tree<'a> = | Leaf of 'a | Branch of BranchData<'a>
and BranchData<'a> = { Children: Tree<'a> list }
let tree: Tree<int> = Branch { Children = [Leaf 42] }
match tree with
| Branch { Children = Leaf n :: _ } -> n
| _ -> 0`;
  assert.equal(run(source).value, 42n);
  assert.throws(() => run(source.replace("and BranchData", "type rec BranchData")), error => error.phase === "type");
});
