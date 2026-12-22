# Security policy

## Supported code

| Branch / tag | Book | Security fixes |
|---|---|---|
| `main`, `edition-2` (tag `v2.0.0` and later) | Second edition | Yes |
| `edition-1` (tag `v1.0-maf-1.20.0`) | First edition | No: kept as published, with its errata |

This repository is the companion code for a book. SmartDocs is a reference architecture, not a
hosted service, so there is nothing running that you could attack; reports are about the code
and its dependencies.

## Reporting a vulnerability

Please **do not open a public issue** for a security problem. Use GitHub's private reporting
instead: open the **Security** tab of this repository and choose **Report a vulnerability**
(<https://github.com/RachidD68/production-grade-rag-with-csharp-and-dotnet/security/advisories/new>).

Include the affected file or package, the branch or tag, and the steps or input that show the
problem. A vulnerability in a third-party package (for example a .NET or NuGet advisory) is
best reported to that package's maintainers; tell me here too if it affects the pinned
versions in `Directory.Packages.props`.

## How dependencies are kept safe

Every package version is pinned centrally in `Directory.Packages.props`, with transitive
pinning on. Restore runs NuGet's vulnerability audit over direct and transitive packages, and
warnings are errors, so a package with a known advisory fails the build until it is pinned to
a fixed version. Dependabot alerts and CodeQL code scanning are enabled on this repository.

For errors in the book or in the code that are not security issues, use the errata issue
template instead.
