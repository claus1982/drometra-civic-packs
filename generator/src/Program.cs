using CivicPacks.Foreign;

if (args.FirstOrDefault(a => a.StartsWith(ForeignCivicPackCommand.VerifyOption, StringComparison.Ordinal)) is { } verify)
    return ForeignCivicPackCommand.Verify(verify[ForeignCivicPackCommand.VerifyOption.Length..], Console.Out) == 0 ? 0 : 1;
if (!ForeignCivicPackCommand.Handles(args)) { Console.Error.WriteLine("Nothing to do: see ForeignCivicPackCommand for the options."); return 2; }
ForeignCivicPackCommand.Run(args, Console.Out);
return 0;
