using System;
using Akka.Cluster.TestKit;
using Akka.Remote.TestKit;
using MultiNodeFactAttribute = Akka.MultiNode.TestAdapter.MultiNodeFactAttribute;

namespace Akka.MultiNode.TestAdapter.SampleTests
{
    public class BadMultiNodeSpecConfig : MultiNodeConfig
    {
        public BadMultiNodeSpecConfig()
        {
           throw new Exception("Some config creation exception");
        }
    }
    
    // This spec must be reported as a failure: its config cannot be built
    public class BadConfigMultiNodeSpec : MultiNodeClusterSpec
    {
        public BadConfigMultiNodeSpec() : this(new BadMultiNodeSpecConfig())
        {
        }

        private BadConfigMultiNodeSpec(BadMultiNodeSpecConfig config) : base(config, typeof(BadConfigMultiNodeSpec))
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

        private SkippedBadConfigMultiNodeSpec(BadMultiNodeSpecConfig config) : base(config, typeof(SkippedBadConfigMultiNodeSpec))
        {
        }

        [MultiNodeFact(Skip = "This spec should be skipped")]
        public void Should_skip()
        {
        }
    }

    // Skipped on purpose, and not a MultiNodeSpec at all: it must stay skipped too
    public class SkippedNotAMultiNodeSpec
    {
        [MultiNodeFact(Skip = "This spec should be skipped")]
        public void Should_skip()
        {
        }
    }
}