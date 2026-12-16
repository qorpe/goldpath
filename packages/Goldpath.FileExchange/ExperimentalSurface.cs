using System.Diagnostics.CodeAnalysis;

// The whole surface ships outside the 1.x SemVer promise (GA readiness §8.3, owner decision Q4):
// a consumer meets GPEXP002 at compile time and opts in knowingly. It is lifted in a 1.x minor once
// the package's adopter proof has run — see the support policy's [Experimental] section.
[assembly: Experimental("GPEXP002", UrlFormat = "https://github.com/qorpe/goldpath/blob/main/docs/guide/support-policy.md#{0}")]
