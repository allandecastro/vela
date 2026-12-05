using System.Runtime.CompilerServices;
using Vela.Localization;

// IMessageSource and DictionaryMessageSource moved to Vela.Messages (same namespace), so a Shared project that targets
// net10.0 too can hold a project's message keys and texts. The forwards keep assemblies compiled against an earlier
// Vela.Plugins working.
[assembly: TypeForwardedTo(typeof(IMessageSource))]
[assembly: TypeForwardedTo(typeof(DictionaryMessageSource))]
