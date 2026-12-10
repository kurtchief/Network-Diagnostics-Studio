using Nds.Core;

var options = new ProbeOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2)).Validate();
if (options.MaxConcurrency < 1) return 1;
Console.WriteLine("PASS foundation configuration validation");
return 0;
