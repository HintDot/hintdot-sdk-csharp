# Contributing

Thank you for wanting to help.

## Issues

Bug reports and feature requests are welcome as issues. For a bug, say which SDK version and engine or
framework version you use, what you did, what you expected and what happened. The SDK's warnings from the log help
most.

Never paste an API key or a player's data into an issue.

## Pull requests

Please open an issue first and wait for an answer before writing code: the SDKs share one wire format
and one set of rules with the HintDot server, so a change here is often a change in every SDK.

Open the pull request against `dev`, not `main`: `main` holds only released versions. A pull request we
agreed on:

- keeps the public calls from throwing: analytics never breaks the game or app
- adds no third-party dependency
- comes with tests, and the existing tests pass
- is made of small commits, each with a message that says what it changes
- says how much of it an AI tool wrote: nothing, autocomplete or research you led, or most of the code
- has every commit signed off (`git commit -s`), which certifies the
  [Developer Certificate of Origin](https://developercertificate.org/): you wrote the change or have
  the right to submit it under this repository's license.

Contributions are licensed under the repository's MIT license.

## Test names

Some tests carry a comment like `/* Scenario C3. */`. The id points to HintDot's internal catalogue of
behaviours every SDK is tested against. It keeps the SDKs in step and needs no action from you.
