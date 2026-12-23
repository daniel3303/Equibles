using Newtonsoft.Json.Linq;

namespace Equibles.Integrations.OpenFigi;

// One job's outcome: its instruments (empty when OpenFIGI maps none), the error OpenFIGI refused it with, or, with
// FailedForNow, no answer yet. Only the last says nothing about the identifier and is worth asking again soon; none of
// them ever decides another job of the request.
public sealed record OpenFigiAnswer(JArray Instruments, string Error, bool FailedForNow = false);
