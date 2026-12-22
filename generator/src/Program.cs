using CivicPacks.Foreign;
using CivicPacks.Format;

if (args.FirstOrDefault(a => a.StartsWith(ForeignCivicPackCommand.VerifyOption, StringComparison.Ordinal)) is { } verify)
    return ForeignCivicPackCommand.Verify(verify[ForeignCivicPackCommand.VerifyOption.Length..], Console.Out) == 0 ? 0 : 1;
if (CivicPackCommand.Handles(args)) { CivicPackCommand.Run(args, Console.Out, TimeProvider.System); return 0; }
if (!ForeignCivicPackCommand.Handles(args)) { Console.Error.WriteLine("Nothing to do: see CivicPackCommand and ForeignCivicPackCommand for the options."); return 2; }
ForeignCivicPackCommand.Run(args, Console.Out);
return 0;
