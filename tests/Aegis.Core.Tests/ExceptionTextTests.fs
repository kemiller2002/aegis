module Aegis.Tests.ExceptionText

// Exception text is written by whatever raised it, so it can hold an address,
// a query string or a credential. It reaches no sink payload and no export
// unless the application asks for it by name.
// Requirements: core 12; additional 40; logging 21.

open System
open Xunit
open Aegis
open Aegis.Integration.GitHub

let private marker = "MARKER-not-a-real-value"
let private at = DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero)

let private configWith rules sinks =
    { Aegis.configure "Demo" None sinks with
        Rules = rules
        Persistence = Blocking
        Now = fun () -> at }

let private classify config scope ex =
    Aegis.faultOf config scope (FaultCode "DEMO.LOAD_FAILED") DataFailure FaultSeverity.Error OperationOnly Transient NoRecovery "The load failed." ex

/// Raises, so the exception carries a real stack trace.
let private failing () : unit =
    raise (IO.IOException($"GET /x?password={marker} failed", TimeoutException $"inner {marker}"))

/// Capture the failure and return the fault with every payload a sink got.
let private captured rules =
    let collector = Sinks.Collector()
    let config = configWith rules [ collector.Sink() ]

    match Aegis.capture config (Aegis.scope config "Load" Map.empty) (classify config) failing with
    | Result.Error fault -> fault, collector.Events
    | Ok() -> failwith "expected a fault"

let private serialize rules ev = Serialization.event rules (EventId "01E1") ev

let private environment =
    { ApplicationVersion = None
      BuildVersion = None
      CommitSha = None
      Branch = None
      DeploymentEnvironment = None
      RuntimeVersion = None
      OperatingSystem = None
      BrowserVersion = None
      SchemaVersion = None
      ComponentVersions = Map.empty }

let private bundleOf faults : Diagnostics.Bundle =
    { GeneratedAt = at
      Application = "Demo"
      Environment = environment
      Faults = faults
      Breadcrumbs = []
      Snapshots = []
      Configuration = Map.empty
      SinkHealth = Map.empty
      RecoveryAttempts = [] }

/// Everything a bundle holds, untruncated, so no field can hide the marker.
let private rendered (bundle: Diagnostics.Bundle) = sprintf "%0A" bundle

let private detailOf (fault: Fault) =
    match fault.Cause with
    | Some(CausedByException detail) -> detail
    | other -> failwith $"expected an exception cause, got {other}"

// -------------------------------------------------------------- sink payloads

[<Fact>]
let ``exception text reaches no sink payload`` () =
    let _, events = captured Redaction.defaultRules
    let payload = Assert.Single events
    Assert.DoesNotContain(marker, payload)

[<Fact>]
let ``a payload still names the exception types and says text was removed`` () =
    let _, events = captured Redaction.defaultRules
    use json = Text.Json.JsonDocument.Parse(List.head events)
    let cause = json.RootElement.GetProperty "cause"
    let text (element: Text.Json.JsonElement) (name: string) = element.GetProperty(name).GetString()

    Assert.Equal("System.IO.IOException", text cause "exceptionType")
    Assert.Equal("System.TimeoutException", text (cause.GetProperty "inner") "exceptionType")
    Assert.Equal(Redaction.Placeholder, text cause "message")
    Assert.Equal(Redaction.Placeholder, text json.RootElement "technicalDetails")

[<Fact>]
let ``exception text reaches no payload in a batch, a suppression or a fault behind a fault`` () =
    let fault, _ = captured Redaction.defaultRules
    let collector = Sinks.Collector()
    let config = configWith Redaction.defaultRules [ collector.Sink() ]
    let behind = { fault with TechnicalDetails = None; Cause = Some(CausedByFault fault) }

    Aegis.reportBatch config [ FaultRecorded fault; FaultRecorded behind; FaultSuppressed(fault, "offline mode") ]
    |> ignore

    Assert.Equal(3, List.length collector.Events)
    collector.Events |> List.iter (fun payload -> Assert.DoesNotContain(marker, payload))

[<Fact>]
let ``exception text carried by a typed failure reaches no payload`` () =
    let fault =
        Translation.toFault
            GitHubFailure.mapping
            (FaultId "F1", CorrelationId "C1", at)
            ("Demo", None)
            "Load"
            Map.empty
            None
            (GitHubFailure.ofException (Text.Json.JsonException marker))

    Assert.DoesNotContain(marker, serialize Redaction.defaultRules (FaultRecorded fault))

[<Fact>]
let ``a sink's own exception text reaches no payload`` () =
    let payload =
        serialize Redaction.defaultRules (SinkFailed("github", FaultCode "AEGIS.SINK.WRITE_FAILED", marker))

    Assert.DoesNotContain(marker, payload)
    Assert.Contains("AEGIS.SINK.WRITE_FAILED", payload)

// -------------------------------------------------------------------- exports

[<Fact>]
let ``exception text does not survive an export, however deep it sits`` () =
    let fault, _ = captured Redaction.defaultRules
    let behind = { fault with Cause = Some(CausedByFault { fault with Cause = Some(CausedByFault fault) }) }
    let bundle = bundleOf [ fault; behind ]
    let exported = Diagnostics.export Redaction.defaultRules bundle

    // Guards against passing because the rendering truncated.
    Assert.Contains(marker, rendered bundle)
    Assert.DoesNotContain(marker, rendered exported)
    Assert.Empty(Diagnostics.leaks Redaction.defaultRules exported)

[<Fact>]
let ``a fault behind a fault has its context redacted on export`` () =
    let fault, _ = captured Redaction.defaultRules
    let inner = { fault with Context = Map [ "password", Public marker ]; Cause = None; TechnicalDetails = None }
    let bundle = bundleOf [ { inner with Context = Map.empty; Cause = Some(CausedByFault inner) } ]

    Assert.NotEmpty(Diagnostics.leaks Redaction.defaultRules bundle)
    Assert.DoesNotContain(marker, rendered (Diagnostics.export Redaction.defaultRules bundle))

[<Fact>]
let ``breadcrumbs attached to a fault are redacted on export`` () =
    let fault, _ = captured Redaction.defaultRules
    let crumb = Diagnostics.crumb at "http" "call" (Map [ "password", Public marker; "method", Public "GET" ])
    let trail = Diagnostics.trail 5 |> Diagnostics.leave crumb
    let bundle = bundleOf [ { fault with Cause = None; TechnicalDetails = None } |> Diagnostics.attach 5 trail None None ]

    Assert.NotEmpty(Diagnostics.leaks Redaction.defaultRules bundle)

    let exported = Diagnostics.export Redaction.defaultRules bundle
    Assert.DoesNotContain(marker, rendered exported)
    Assert.Equal(Public "GET", exported.Faults.Head.Diagnostics.Breadcrumbs.Head.Data.["method"])

[<Fact>]
let ``the leak check reports exception text`` () =
    let fault, _ = captured Redaction.defaultRules
    let found = Diagnostics.leaks Redaction.defaultRules (bundleOf [ fault ]) |> List.filter (fun (_, value) -> value.Contains marker)
    // The technical details, the exception and its inner exception.
    Assert.Equal(3, List.length found)

[<Fact>]
let ``an export keeps the exception types, the stack frames and the fingerprint`` () =
    let fault, _ = captured Redaction.defaultRules
    let exported = (Diagnostics.export Redaction.defaultRules (bundleOf [ fault ])).Faults.Head
    let before, after = detailOf fault, detailOf exported

    Assert.Equal(before.ExceptionType, after.ExceptionType)
    Assert.Equal(before.Inner.Value.ExceptionType, after.Inner.Value.ExceptionType)
    Assert.Contains("failing", after.StackTrace.Value)
    Assert.Equal(before.StackTrace, after.StackTrace)
    Assert.Equal(Lifecycle.fingerprint fault, Lifecycle.fingerprint exported)

[<Fact>]
let ``a stack trace filled from the whole exception keeps its frames and loses its message`` () =
    // ex.ToString() puts the message above the frames.
    let fault, _ = captured Redaction.defaultRules
    let detail = detailOf fault
    let noisy = { detail with StackTrace = Some $"System.IO.IOException: {marker}\n second line {marker}\n{detail.StackTrace.Value}" }
    let bundle = bundleOf [ { fault with Cause = Some(CausedByException noisy) } ]
    let exported = Diagnostics.export Redaction.defaultRules bundle

    Assert.DoesNotContain(marker, rendered exported)
    Assert.Equal(detail.StackTrace, (detailOf exported.Faults.Head).StackTrace)

[<Theory>]
[<InlineData("   at Demo.Load(String path) in /src/Load.fs:line 12")>]
[<InlineData("   at Demo.Load(String path)")>]
[<InlineData("  at Demo.Load (System.String path) [0x00012] in <9f3c>:0 ")>]
[<InlineData("   at Demo.Load(String) + 0x1c")>]
[<InlineData("--- End of stack trace from previous location ---")>]
let ``the frame shapes .NET writes are kept`` (line: string) =
    Assert.Equal(line, Redaction.stackFrames Redaction.defaultRules line)

// --------------------------------------------------------------------- opt in

[<Fact>]
let ``an application that opts in gets exception text in sinks and in the exported cause`` () =
    let rules = Redaction.keepExceptionText Redaction.defaultRules
    let fault, events = captured rules
    let exported = Diagnostics.export rules (bundleOf [ fault ])

    Assert.Contains($"\"technicalDetails\":\"GET /x?password={marker} failed\"", List.head events)
    Assert.Contains($"\"message\":\"inner {marker}\"", List.head events)
    Assert.Equal(fault.Cause, exported.Faults.Head.Cause)
    Assert.True exported.Faults.Head.TechnicalDetails.IsNone
    Assert.Empty(Diagnostics.leaks rules exported)

[<Fact>]
let ``opting in to exception text leaves every other rule in force`` () =
    let rules = Redaction.keepExceptionText Redaction.defaultRules
    let redacted = Redaction.apply rules (Map [ "password", Public marker; "note", Secret marker ])
    Assert.All(redacted.Values, (fun value -> Assert.Equal(Redaction.Placeholder, value)))

[<Fact>]
let ``the reason a recovery attempt failed is exception text`` () =
    let attempt =
        { Action = NoRecovery
          AttemptNumber = 1
          Actor = Application
          Timestamp = at
          CorrelationId = CorrelationId "C1"
          Outcome = FailedWith marker }

    let bundle = { bundleOf [] with RecoveryAttempts = [ attempt ] }
    let exported = Diagnostics.export Redaction.defaultRules bundle

    Assert.DoesNotContain(marker, rendered exported)
    Assert.Equal(FailedWith Redaction.Placeholder, exported.RecoveryAttempts.Head.Outcome)
    Assert.Equal<(string * string) list>([ "recovery.failedWith", marker ], Diagnostics.leaks Redaction.defaultRules bundle)
    Assert.Empty(Diagnostics.leaks Redaction.defaultRules exported)

    let kept = Redaction.keepExceptionText Redaction.defaultRules
    Assert.Equal(FailedWith marker, (Diagnostics.export kept bundle).RecoveryAttempts.Head.Outcome)

[<Fact>]
let ``a long line that is almost a frame is judged quickly`` () =
    // With backtracking this line took about a minute.
    let line = "at " + String.replicate 2700 "() in " + "!"
    let work = Threading.Tasks.Task.Run(fun () -> Redaction.stackFrames Redaction.defaultRules line)
    Assert.True(work.Wait(TimeSpan.FromSeconds 10.0), "stackFrames did not finish in 10 seconds")
    Assert.Equal("", work.Result)
