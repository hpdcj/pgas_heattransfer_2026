using System.Collections.Generic;
using UnifiedHeatSimulation.Core;

namespace UnifiedHeatSimulation.Simulations.Distributed;

public interface IDistributedSimulation
{
    string Title { get; }
    void Run();
    void RunMaster();
    void RunWorker();
}
