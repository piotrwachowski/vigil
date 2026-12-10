import { useQuery } from '@tanstack/react-query';
import { type AgentView, listAgents } from '@/api/generated';
import { listOf } from '@/investigation/queries';
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert';
import { Skeleton } from '@/components/ui/skeleton';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { Entity } from '@/components/vigil/Entity';
import { agentName } from '@/lib/format';

const placements: Record<string, string> = { ChildWorkflow: 'Own workflow', InWorkflow: "In caller's workflow" };

/** Agent Explorer: the catalog the worker published (read-only): who does what, with which tools and model. */
export function AgentCatalog() {
  const agents = useQuery({
    queryKey: ['agents'],
    queryFn: async () => listOf<AgentView>(await listAgents(), 'The agent catalog'),
  });

  return (
    <div className="flex h-full min-h-0 flex-col">
      <header className="px-6 pt-6 pb-4">
        <h1 className="text-2xl font-semibold tracking-tight">Agents</h1>
        <p className="text-sm text-muted-foreground">The agents the SOC manager can delegate to, as the worker published them. Prompts and credentials stay on the worker.</p>
      </header>
      <div className="min-h-0 flex-1 overflow-auto px-6 pb-6">
        {agents.isPending ? (
          <Skeleton className="h-64 w-full" />
        ) : agents.isError ? (
          <Alert variant="destructive">
            <AlertTitle>The agent catalog could not be loaded</AlertTitle>
            <AlertDescription>The worker publishes it when it starts; check that the worker and the API run.</AlertDescription>
          </Alert>
        ) : (
          <Table className="rounded-lg border">
            <TableHeader>
              <TableRow>
                <TableHead className="pl-4">Agent</TableHead>
                <TableHead>What it does</TableHead>
                <TableHead>Runs</TableHead>
                <TableHead>Tools</TableHead>
                <TableHead className="pr-4">Can ask</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {[...agents.data].sort((a, b) => a.name.localeCompare(b.name)).map((agent) => (
                <TableRow key={agent.name} className="align-top even:bg-stripe">
                  <TableCell className="pl-4">
                    <span className="block font-medium">{agentName(agent.name)}</span>
                    <span className="text-xs text-muted-foreground">model {agent.modelAlias}</span>
                  </TableCell>
                  <TableCell className="max-w-md whitespace-normal">{agent.description}</TableCell>
                  <TableCell className="whitespace-nowrap">{placements[agent.placement] ?? agent.placement}</TableCell>
                  <TableCell className="whitespace-normal">
                    {agent.tools.length === 0 ? (
                      <span className="text-muted-foreground">None</span>
                    ) : (
                      <ul className="flex flex-col gap-0.5">
                        {agent.tools.map((tool) => (
                          <li key={tool}>
                            <Entity>{tool}</Entity>
                          </li>
                        ))}
                      </ul>
                    )}
                  </TableCell>
                  <TableCell className="pr-4 whitespace-normal">
                    {agent.collaborators.length === 0 ? <span className="text-muted-foreground">Nobody</span> : agent.collaborators.map(agentName).join(', ')}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </div>
    </div>
  );
}
