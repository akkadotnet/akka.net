using System;
using Akka.Cluster.TestKit;
using Akka.Remote.TestKit;
using MultiNodeFactAttribute = Akka.MultiNode.TestAdapter.MultiNodeFactAttribute;

namespace Akka.MultiNode.TestAdapter.SampleTests
{
    // Specs whose roles cannot be worked out. The adapter must report each of them as a failure,
    // except the one that is skipped on purpose.

    public abstract class AbstractMultiNodeSpecConfig : MultiNodeConfig
    {
    }

    public sealed class ConcreteMultiNodeSpecConfig : AbstractMultiNodeSpecConfig
    {
        public ConcreteMultiNodeSpecConfig()
        {
            Role("first");
        }
    }

    public abstract class AbstractConfigParameterSpecBase : MultiNodeClusterSpec
    {
        protected AbstractConfigParameterSpecBase(AbstractMultiNodeSpecConfig config, Type type) : base(config, type)
        {
        }
    }

    // The only constructor that takes a config takes the abstract one, which cannot be created
    public class AbstractConfigParameterMultiNodeSpec : AbstractConfigParameterSpecBase
    {
        public AbstractConfigParameterMultiNodeSpec()
            : base(new ConcreteMultiNodeSpecConfig(), typeof(AbstractConfigParameterMultiNodeSpec))
        {
        }

        [MultiNodeFact]
        public void Should_not_be_started()
        {
        }
    }

    // The config is not the first constructor parameter
    public class ConfigNotFirstMultiNodeSpec : MultiNodeClusterSpec
    {
        public ConfigNotFirstMultiNodeSpec() : this("unused", new ConcreteMultiNodeSpecConfig())
        {
        }

        private ConfigNotFirstMultiNodeSpec(string unused, ConcreteMultiNodeSpecConfig config)
            : base(config, typeof(ConfigNotFirstMultiNodeSpec))
        {
        }

        [MultiNodeFact]
        public void Should_not_be_started()
        {
        }
    }

    // Skipped on purpose, and its config throws: it must stay skipped
    public class SkippedBadConfigMultiNodeSpec : MultiNodeClusterSpec
    {
        public SkippedBadConfigMultiNodeSpec() : this(new BadMultiNodeSpecConfig())
        {
        }

        private SkippedBadConfigMultiNodeSpec(BadMultiNodeSpecConfig config)
            : base(config, typeof(SkippedBadConfigMultiNodeSpec))
        {
        }

        [MultiNodeFact(Skip = "This spec should be skipped")]
        public void Should_skip()
        {
        }
    }
}
