namespace Aegis

open System

/// The operator- and agent-facing diagnostic layer: what led up to a fault,
/// what the environment was, and how to export that safely.
/// Requirements: additional 2, 10, 11, 12, 13, 40.
module Diagnostics =

    /// Bounded: breadcrumb history must not grow without limit.
    /// Requirement: additional 2.
    type Trail =
        { Entries: Breadcrumb list
          Capacity: int
          Dropped: int }

    let trail capacity =
        { Entries = []
          Capacity = max 1 capacity
          Dropped = 0 }

    let leave (crumb: Breadcrumb) (t: Trail) =
        let appended = t.Entries @ [ crumb ]

        if List.length appended <= t.Capacity then
            { t with Entries = appended }
        else
            { t with
                Entries = List.tail appended
                Dropped = t.Dropped + 1 }

    let crumb at category message data =
        { At = at
          Category = category
          Message = message
          Data = data }

    /// The most recent crumbs, oldest first, for attaching to a fault.
    let recent count (t: Trail) =
        let entries = t.Entries
        let skip = max 0 (List.length entries - count)
        entries |> List.skip skip

    /// Enough to answer "did this start after commit X" and "which build
    /// produced this". Requirement: additional 11.
    let deploymentIdentity (env: EnvironmentInfo) =
        [ "commit", env.CommitSha
          "build", env.BuildVersion
          "branch", env.Branch
          "environment", env.DeploymentEnvironment ]
        |> List.choose (fun (key, value) -> value |> Option.map (fun v -> key, v))
        |> Map.ofList

    /// Attach the most recent crumbs, and any environment or snapshot
    /// material, to a fault. This is what makes additional 2, 10, 11 and 12
    /// more than type definitions.
    let attach (count: int) (trail: Trail) (environment: EnvironmentInfo option) (snapshot: SnapshotReference option) (fault: Fault) =
        { fault with
            Diagnostics =
                { Breadcrumbs = recent count trail
                  Environment = environment
                  Snapshot = snapshot } }

    /// A portable, machine-readable bundle for human or agent analysis.
    /// Requirement: additional 13.
    type Bundle =
        { GeneratedAt: DateTimeOffset
          Application: string
          Environment: EnvironmentInfo
          Faults: Fault list
          Breadcrumbs: Breadcrumb list
          Snapshots: SnapshotReference list
          /// Configuration metadata with secrets already removed.
          Configuration: Map<string, string>
          SinkHealth: Map<string, string>
          RecoveryAttempts: RecoveryAttempt list }

    let private exportCrumb rules (crumb: Breadcrumb) =
        { crumb with
            Data =
                Redaction.apply rules crumb.Data
                |> Map.map (fun _ value -> Public value) }

    let rec private exportDetail rules (detail: ExceptionDetail) =
        { detail with
            Message = Redaction.exceptionText rules detail.Message
            StackTrace = detail.StackTrace |> Option.map (Redaction.stackFrames rules)
            Inner = detail.Inner |> Option.map (exportDetail rules) }

    /// A fault carries redactable material at every level: its context, its
    /// breadcrumbs, and whatever caused it.
    let rec private exportFault rules (fault: Fault) =
        { fault with
            Context =
                Redaction.apply rules fault.Context
                |> Map.map (fun _ value -> Public value)
            // Technical detail is for developers, not for export.
            TechnicalDetails = None
            Diagnostics =
                { fault.Diagnostics with
                    Breadcrumbs = fault.Diagnostics.Breadcrumbs |> List.map (exportCrumb rules) }
            Cause =
                fault.Cause
                |> Option.map (function
                    | CausedByException detail -> CausedByException(exportDetail rules detail)
                    | CausedByFault inner -> CausedByFault(exportFault rules inner)) }

    let private exportAttempt rules (attempt: RecoveryAttempt) =
        { attempt with
            Outcome =
                match attempt.Outcome with
                | FailedWith reason -> FailedWith(Redaction.exceptionText rules reason)
                | Succeeded
                | AwaitingVerification -> attempt.Outcome }

    /// Export applies redaction after all aggregation and immediately before
    /// output, so a bundle can never become a way around sink redaction.
    /// Requirement: additional 40.
    let export (rules: Redaction.Rule list) (bundle: Bundle) =
        let redactedConfiguration =
            bundle.Configuration
            |> Map.map (fun key value -> Public value)
            |> Redaction.apply rules

        { bundle with
            Faults = bundle.Faults |> List.map (exportFault rules)
            Breadcrumbs = bundle.Breadcrumbs |> List.map (exportCrumb rules)
            Configuration = redactedConfiguration
            RecoveryAttempts = bundle.RecoveryAttempts |> List.map (exportAttempt rules) }

    /// Whether anything in a bundle still carries a value that should have
    /// been removed. A redacted entry keeps its key with the placeholder --
    /// the same shape a sink receives, so a reader can see something was
    /// removed -- so a surviving *value* is what counts as a leak, not a
    /// surviving key. Exception text counts wherever it sits, unless the rules
    /// keep it. Requirement: additional 40.
    let leaks (rules: Redaction.Rule list) (bundle: Bundle) =
        let offending (context: Map<string, ContextValue>) =
            context
            |> Map.toList
            |> List.choose (fun (key, value) ->
                match Redaction.decide rules key value with
                | Redaction.Kept _ -> None
                | Redaction.Masked _
                | Redaction.Dropped _ ->
                    if value.Raw = Redaction.Placeholder then None else Some(key, value.Raw))

        let offendingText name (text: string) =
            if Redaction.exceptionText rules text = text then [] else [ name, text ]

        let rec fromDetail (detail: ExceptionDetail) =
            let trace =
                detail.StackTrace
                |> Option.filter (fun trace -> Redaction.stackFrames rules trace <> trace)
                |> Option.map (fun trace -> "cause.stackTrace", trace)
                |> Option.toList

            offendingText "cause.message" detail.Message
            @ trace
            @ (detail.Inner |> Option.map fromDetail |> Option.defaultValue [])

        let rec fromFault (fault: Fault) =
            offending fault.Context
            @ (fault.Diagnostics.Breadcrumbs |> List.collect (fun crumb -> offending crumb.Data))
            @ (fault.TechnicalDetails |> Option.map (offendingText "technicalDetails") |> Option.defaultValue [])
            @ (match fault.Cause with
               | Some(CausedByException detail) -> fromDetail detail
               | Some(CausedByFault inner) -> fromFault inner
               | None -> [])

        let fromFaults = bundle.Faults |> List.collect fromFault
        let fromCrumbs = bundle.Breadcrumbs |> List.collect (fun c -> offending c.Data)

        let fromConfig =
            bundle.Configuration |> Map.map (fun _ v -> Public v) |> offending

        let fromAttempts =
            bundle.RecoveryAttempts
            |> List.collect (fun attempt ->
                match attempt.Outcome with
                | FailedWith reason -> offendingText "recovery.failedWith" reason
                | Succeeded
                | AwaitingVerification -> [])

        fromFaults @ fromCrumbs @ fromConfig @ fromAttempts
