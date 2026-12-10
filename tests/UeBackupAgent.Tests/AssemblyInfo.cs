using Microsoft.VisualStudio.TestTools.UnitTesting;

// The suite exercises real files on disk, a loopback HTTP server and named mutexes; running test
// classes in parallel would create cross-talk, so the assembly runs sequentially.
[assembly: DoNotParallelize]
