namespace PackageShaped
{
    // The pipeline package's attributes (Unity.Pipeline.Attributes, com.unity.pipeline 1.1): the service finds
    // custom commands by attribute name, so these stand in for them.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class CliCommandAttribute : Attribute
    {
        public CliCommandAttribute(string group, string name, string description) { Group = group; Name = name; Description = description; }
        public CliCommandAttribute(string name, string description)
        {
            var dot = name.LastIndexOf('.');
            Group = dot < 0 ? "global" : name[..dot];
            Name = dot < 0 ? name : name[(dot + 1)..];
            Description = description;
        }
        public CliCommandAttribute(string description) { Description = description; }
        public string? Group { get; }
        public string? Name { get; }
        public string Description { get; }
        public string[] Tags { get; set; } = [];
    }

    [AttributeUsage(AttributeTargets.Parameter)]
    public sealed class CliArgAttribute(string name, string description) : Attribute
    {
        public string Name { get; } = name;
        public string Description { get; } = description;
        public bool Required { get; set; }
    }

    public static class Commands
    {
        [CliCommand("demo", "ring", "Place copies of a prefab in a ring.")]
        public static object Ring(Unity.DataModel.Commands.ICommandContext context, [CliArg("count", "How many.")] int count = 3) => new { count };

        [CliCommand("demo.tools.line", "Place copies in a line.")]
        public static object Line(Unity.DataModel.Commands.ICommandContext context) => new { };

        [CliCommand("plain_name", "A command in the global group.")]
        public static object Plain(Unity.DataModel.Commands.ICommandContext context) => new { };
    }
}
