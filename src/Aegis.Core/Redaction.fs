namespace Aegis

open System

/// Redaction is applied before an event reaches any sink: a sink is never
/// responsible for deciding whether a credential is safe to persist.
/// Requirements: core 11, 12; additional 27, 40; logging 21.
module Redaction =

    [<Literal>]
    let Placeholder = "[redacted]"

    /// A rule decides, from a context key, whether the value must be removed
    /// regardless of its declared classification.
    type Rule =
        { Name: string
          AppliesTo: string -> bool }

    let private containsAny (needles: string list) (key: string) =
        let k = key.ToLowerInvariant()
        needles |> List.exists (fun n -> k.Contains n)

    /// Keys that must never be recorded. Requirements: core 12, logging 21.
    let defaultRules =
        [ { Name = "credentials"
            AppliesTo =
              containsAny
                  [ "token"; "password"; "passwd"; "secret"; "apikey"; "api-key"; "api_key"
                    "authorization"; "auth-header"; "cookie"; "session"; "privatekey"
                    "private-key"; "private_key"; "credential"; "bearer"; "signature" ] } ]

    /// Applications register additional rules; they are additive and never
    /// remove the defaults. Requirements: core 12, logging 21.
    let withRule rule rules = rule :: rules

    [<Literal>]
    let private KeepExceptionTextRule = "aegis:keep-exception-text"

    /// Opt in to recording exception text as it was written. Exception text
    /// can hold an address, a query string or a credential, and no rule
    /// filters inside it, so it is left out unless an application adds this.
    /// Every other rule still applies. Requirements: core 12; logging 21.
    let keepExceptionText (rules: Rule list) =
        withRule
            { Name = KeepExceptionTextRule
              AppliesTo = fun _ -> false }
            rules

    let keepsExceptionText (rules: Rule list) =
        rules |> List.exists (fun rule -> rule.Name = KeepExceptionTextRule)

    /// Free text that came, or may have come, from an exception.
    let exceptionText (rules: Rule list) (text: string) =
        if keepsExceptionText rules then text else Placeholder

    let private frame =
        Text.RegularExpressions.Regex(
            @"^\s*(at .+\(.*\)( in .+:line \d+| \[0x[0-9a-fA-F]+\] in <[^>]*>:\d+| \+ 0x[0-9a-fA-F]+)?|--- End of [a-z ]+ ---)?\s*$",
            // A trace can hold any text, so matching takes linear time.
            Text.RegularExpressions.RegexOptions.CultureInvariant
            ||| Text.RegularExpressions.RegexOptions.NonBacktracking
        )

    /// A stack trace reduced to its frames. A trace filled from
    /// `ex.ToString()` also carries the message, which is removed here, except
    /// for a message line that is itself written like a frame.
    let stackFrames (rules: Rule list) (stackTrace: string) =
        if keepsExceptionText rules then
            stackTrace
        else
            stackTrace.Split '\n' |> Array.filter frame.IsMatch |> String.concat "\n"

    let private ruleHit rules key =
        rules |> List.tryFind (fun r -> r.AppliesTo key)

    /// Outcome of redacting one value, so suppression is observable rather
    /// than silent. Requirement: core 7 applied to redaction.
    type Decision =
        | Kept of string
        | Masked of reason: string
        | Dropped of reason: string

    /// Secret is never persisted. Sensitive is masked. A rule hit on the key
    /// drops the value whatever its classification, because a mislabelled
    /// credential is still a credential.
    let decide rules (key: string) (value: ContextValue) =
        match ruleHit rules key, value with
        | Some rule, _ -> Dropped $"rule:{rule.Name}"
        | None, Secret _ -> Dropped "classification:secret"
        | None, Sensitive _ -> Masked "classification:sensitive"
        | None, Public v -> Kept v
        | None, Internal v -> Kept v

    /// Redacted context ready for a sink: dropped keys are retained with the
    /// placeholder so a reader can see that something was removed.
    let apply rules (context: Map<string, ContextValue>) =
        context
        |> Map.map (fun key value ->
            match decide rules key value with
            | Kept v -> v
            | Masked _
            | Dropped _ -> Placeholder)

    /// Which keys were removed or masked, for diagnostics about redaction itself.
    let audit rules (context: Map<string, ContextValue>) =
        context
        |> Map.toList
        |> List.choose (fun (key, value) ->
            match decide rules key value with
            | Kept _ -> None
            | Masked reason -> Some(key, reason)
            | Dropped reason -> Some(key, reason))
