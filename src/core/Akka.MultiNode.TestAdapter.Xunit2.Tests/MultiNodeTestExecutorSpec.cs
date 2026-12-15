using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Akka.MultiNode.TestAdapter.Internal;
using Akka.MultiNode.TestAdapter.SampleTests;
using Akka.MultiNode.TestAdapter.SampleTests.Metadata;
using Akka.MultiNode.TestAdapter.Xunit2.Tests.Helpers;
using Akka.Remote.TestKit;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Akka.MultiNode.TestAdapter.Xunit2.Tests
{
    [Collection(TestCollections.MultiNode)]
    public class MultiNodeTestExecutorSpec
    {
        private readonly string _sampleTestsAssemblyPath;

        public MultiNodeTestExecutorSpec()
        {
            // AssertionOptions.FormattingOptions.MaxLines = 1000;
            
            _sampleTestsAssemblyPath = Path.GetFullPath(SampleTestsMetadata.AssemblyFileName);
            File.Exists(_sampleTestsAssemblyPath).Should().BeTrue($"Assemblies with samples should exist at {_sampleTestsAssemblyPath}");
            CommandLine.Initialize(new []{"-Dmultinode.test-runner=\"multinode\""});
        }
        
        // The adapter's own Discovery keeps only MultiNodeTestCase; a spec that cannot be loaded is reported as another kind
        private sealed class AllTestCasesDiscovery : Discovery
        {
            public AllTestCasesDiscovery(string assemblyPath) : base(assemblyPath)
            {
            }

            public List<ITestCase> AllTestCases { get; } = new List<ITestCase>();

            public override bool OnMessage(IMessageSinkMessage message)
            {
                if (message is ITestCaseDiscoveryMessage discovered)
                    AllTestCases.AddRange(discovered.TestCases);
                return base.OnMessage(message);
            }
        }

        [Fact]
        public void Should_run_tests_and_report_results()
        {
            using (var controller = new XunitFrontController(AppDomainSupport.IfAvailable, _sampleTestsAssemblyPath))
            {
                using (var discovery = new AllTestCasesDiscovery(_sampleTestsAssemblyPath))
                {
                    controller.Find(false, discovery, TestFrameworkOptions.ForDiscovery());
                    discovery.Finished.WaitOne();
                    discovery.Errors.Count.Should().Be(0);
                    
                    // Test cases are serialized between discovery and execution
                    var testCases = discovery.AllTestCases
                        .Select(tc => controller.Deserialize(controller.Serialize(tc)))
                        .ToList();

                    using (var sink = new TestSink())
                    {
                        controller.RunTests(testCases, sink, TestFrameworkOptions.ForExecution(
                            new TestAssemblyConfiguration { ParallelizeTestCollections = false }));
                        sink.Finished.WaitOne(TimeSpan.FromMinutes(10)).Should().BeTrue("Test execution timed out");

                        // 7 multi-node specs, plus IgnoredXunitTest (a plain skipped [Fact])
                        sink.TestResults.Count.Should().Be(8);
                        
                        Should_report_passes(sink);
                        Should_report_failures(sink);
                        Should_report_failures_for_one_node(sink);
                        Should_report_skipped_specs(sink);
                        Should_report_specs_with_bad_config_as_failures(sink);
                        Should_skip_skipped_specs_with_bad_config(sink);
                    }
                }
            }
        }
        
        private void Should_report_passes(TestSink sink)
        {
            var passed = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName
                .Contains(nameof(SampleMultiNodeSpec)));
            passed.Should().NotBeNull();
            passed.Passed.Should().BeTrue("Should report failed spec result");
            passed.RunSummary.Total.Should().Be(2);
            passed.RunSummary.Failed.Should().Be(0);
            passed.RunSummary.Skipped.Should().Be(0);
        }

        private void Should_report_failures(TestSink sink)
        {
            var failed = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName
                .Contains($".{nameof(FailedMultiNodeSpec)}"));
            failed.Should().NotBeNull();
            failed.Failed.Should().BeTrue("Should report failed spec result");
            failed.RunSummary.Total.Should().Be(2);
            failed.RunSummary.Failed.Should().Be(2);
        }
        
        private void Should_report_failures_for_one_node(TestSink sink)
        {
            var oneFailed = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName
                .Contains(nameof(OneNodeFailedMultiNodeSpec)));
            
            oneFailed.Should().NotBeNull();
            oneFailed.Failed.Should().BeTrue();
            oneFailed.RunSummary.Total.Should().Be(2);
            oneFailed.RunSummary.Failed.Should().Be(1, "Should report failed spec result when only one node failed");
            oneFailed.RunSummary.Skipped.Should().Be(0, "Should still contain not-failed results");
        }
        
        private void Should_report_skipped_specs(TestSink sink)
        {
            var skipped = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName
                .Contains(nameof(SkippedMultiNodeSpec)));

            skipped.Should().NotBeNull();
            skipped.RunSummary.Total.Should().Be(2);
            skipped.RunSummary.Skipped.Should().Be(2, "When skipped, all nodes should be skipped");
            skipped.Skipped.Should().BeTrue("Should report skipped spec result");
        }
        
        private void Should_report_specs_with_bad_config_as_failures(TestSink sink)
        {
            var broken = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName.Contains($".{nameof(BadConfigMultiNodeSpec)}"));

            broken.Should().NotBeNull("{0} should be reported", nameof(BadConfigMultiNodeSpec));
            broken!.RunSummary.Total.Should().Be(1);
            broken.RunSummary.Failed.Should().Be(1, "a spec that can not build its config is a failure");
            broken.FailureMessages.Should().Contain(m => m.Contains(nameof(BadConfigMultiNodeSpec)), "the failure should name the spec");
        }

        private void Should_skip_skipped_specs_with_bad_config(TestSink sink)
        {
            // A spec skipped on purpose stays skipped when its roles can not be worked out
            foreach (var name in new[] { nameof(SkippedBadConfigMultiNodeSpec), nameof(SkippedNotAMultiNodeSpec) })
            {
                var skipped = sink.TestResults.FirstOrDefault(r => r.TestCase.DisplayName.Contains($".{name}"));

                skipped.Should().NotBeNull("{0} should be reported", name);
                skipped!.RunSummary.Total.Should().Be(1);
                skipped.RunSummary.Skipped.Should().Be(1, "{0} is skipped on purpose", name);
            }
        }
    }
}
