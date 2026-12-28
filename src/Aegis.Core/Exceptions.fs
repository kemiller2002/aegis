namespace Aegis

open System

/// What a raised exception means, before anything is made of it. Shared by the
/// boundaries that catch, so each one lets the same exceptions through.
/// Requirements: core 19, 29.
module internal Exceptions =

    /// Programming defects must be distinguishable and must fail loudly rather
    /// than becoming a harmless warning. Requirement: core 19.
    let isProgrammingDefect (ex: exn) =
        match ex with
        | :? NullReferenceException
        | :? IndexOutOfRangeException
        | :? InvalidOperationException
        | :? ArgumentException -> true
        | _ -> false

    /// A timeout is an infrastructure failure, not a cancellation, even when
    /// it arrives dressed as one: HttpClient reports its own Timeout as a
    /// TaskCanceledException whose inner exception is a TimeoutException.
    /// Requirements: core 29; aegis#13 AEGIS-QUAL-003.
    let rec isTimeout (ex: exn) =
        match ex with
        | :? TimeoutException -> true
        | :? OperationCanceledException as cancelled ->
            cancelled.InnerException |> Option.ofObj |> Option.exists isTimeout
        | _ -> false

    /// Cancellation is not a failure: it may mean the user navigated away or a
    /// newer request superseded this one. A timeout is excluded, because
    /// nobody asked for it: it is a failure and must reach the fault model.
    /// Requirement: core 29.
    let isCancellation (ex: exn) =
        match ex with
        | :? OperationCanceledException -> not (isTimeout ex)
        | _ -> false

    /// The exception a task failed with, when `Wait` or `Result` wrapped it.
    /// Several failures at once stay as they are: none of them is the one.
    let rec waitedFor (ex: exn) =
        match ex with
        | :? AggregateException as wrapped when wrapped.InnerExceptions.Count = 1 -> waitedFor wrapped.InnerExceptions[0]
        | _ -> ex
