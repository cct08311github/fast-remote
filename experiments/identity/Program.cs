using FastRemote.Identity;

// One program with several parts. "outer" is what the script starts; the others are started by it. "selftest" looks at the
// parts that need no Windows and runs anywhere.
return args switch
{
    ["outer", var results] => Outer.Run(results),
    ["drive", var results] => Driver.Run(results),
    ["connection", var names] => Connection.Run(names == "local"),
    ["attack"] => Attacker.Run(),
    ["selftest"] => Pure.SelfTest(),
    _ => 2,
};
