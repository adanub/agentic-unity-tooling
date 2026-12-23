using System;

namespace Adanub.UnityMcp.Editor
{
    /// <summary>
    /// A route's answer with work that runs on the main thread only once the answer has been sent:
    /// work that can reload the assemblies would otherwise drop the connection the answer goes out on.
    /// </summary>
    internal sealed class AnswerThenRun
    {
        public AnswerThenRun(object answer, Action work)
        {
            Answer = answer;
            Work = work;
        }

        public object Answer { get; }
        public Action Work { get; }
    }
}
