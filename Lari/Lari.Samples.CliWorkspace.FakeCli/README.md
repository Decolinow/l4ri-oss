# Lari.Samples.CliWorkspace.FakeCli

A stand-in for a coding CLI, used by the [CLI workspace example](../Lari.Samples.CliWorkspace/README.md) and its tests. It is not an example on its own and you do not run it: building `Lari.Samples.CliWorkspace` builds it and copies it to the `fake-cli/` folder of the output. It talks only to the two loopback addresses it is given. The script it follows is described at the top of [Program.cs](Program.cs).
