# Aegis.Integration.GitHub

A typed GitHub failure model for [Aegis](https://www.nuget.org/packages/EchelonFoundry.Aegis.Core),
and the translation mapping that turns raw GitHub API failures into Aegis
faults at the boundary.

## Install

```
dotnet add package EchelonFoundry.Aegis.Integration.GitHub
```

## What it does

`GitHubFailure.T` is a closed, typed model of what can go wrong calling
GitHub — authentication, rate limiting (with the server's retry-after),
repository-not-found, conflict, timeout, network-unavailable — built with
`ofResponse` (or `ofStatus`) and `ofException` from the raw HTTP response or exception. A
`Translation.Mapping<GitHubFailure.T>` declares each case's failure domain,
blast radius, retention and dependencies, so no raw `HttpRequestException`
or `JsonException` ever crosses into your domain code.

```fsharp
let limits : GitHubFailure.Limits =
    { RetryAfter = retryAfter     // retry-after
      Remaining = remaining       // x-ratelimit-remaining
      ResetsAfter = resetsAfter } // time left until x-ratelimit-reset

match GitHubFailure.ofResponse repository status limits with
| Some failure -> Translation.toFault GitHubFailure.mapping identity application operation context None failure |> handle
| None -> ()
```

GitHub reports a reached limit as 403 or 429. A 403 with a retry time or no
remaining quota becomes `RateLimited`; any other 403 is a sign-in failure.
`ofStatus` takes only the retry time.

Source: [github.com/kemiller2002/aegis](https://github.com/kemiller2002/aegis) · License: PolyForm-Noncommercial-1.0.0
