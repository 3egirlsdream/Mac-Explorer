using Xunit;

namespace MacExplorer.AwAUI.Tests;

// The modal stack and LocalizationService.Current are application-wide.
[CollectionDefinition("AwAUIViewsAndDialogs", DisableParallelization = true)]
public sealed class SerialUiCollection { }
