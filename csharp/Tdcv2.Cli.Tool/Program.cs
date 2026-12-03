// The process wrapper, and nothing else.
//
// Every decision lives in Tdcv2.Cli.Main, which takes its two writers as parameters and returns an
// exit code rather than calling Environment.Exit. That is what lets the whole command line be driven
// by the shared cli.json fixture in-process — a CLI tested by spawning processes is slow enough that
// it gets tested less, and the exit code is half the contract.
//
// Stdout goes in twice: the console's writer for what people read, the raw stream for generated
// rows (see Main.Run). The console's stream is the one to take, not a file opened on descriptor 1:
// it writes with write(2) where a file stream would pwrite at an offset it read once, which breaks
// `>>` and a shell group sharing the descriptor; and it drops writes to a pipe whose reader has
// gone (`| head`) instead of raising them, so that run still ends quietly with exit 0.
using Stream rows = Console.OpenStandardOutput();
return Tdcv2.Cli.Main.Run(args, Console.Out, Console.Error, rows);
