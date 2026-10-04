using CommandLine;

namespace mode13hx.Configuration;

[Verb("test", HelpText = "Run the test of the engine.")]
public class TestOptions : CommonOptions
{
    // add params as needed

    // Local extension (see VENDOR.md): run the test verb through the mode13hx.Input layer and print the connected devices
    // and control changes once per second.
    [Option("input-log", Default = false, HelpText = "Use the action-binding input layer (keyboard, mouse, SDL gamepads) and log devices and control changes once per second.")]
    public bool InputLog { get; set; }
}
