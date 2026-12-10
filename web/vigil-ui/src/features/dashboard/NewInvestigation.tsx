import { useQueryClient } from '@tanstack/react-query';
import { useNavigate } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import { useState } from 'react';
import { createInvestigation } from '@/api/generated';
import { Button } from '@/components/ui/button';
import { Dialog, DialogClose, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from '@/components/ui/dialog';
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field';
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import { Spinner } from '@/components/ui/spinner';
import { Textarea } from '@/components/ui/textarea';
import { toast } from '@/components/ui/toast';
import { problemText } from '@/investigation/useHumanCommands';
import { scenarios } from './scenarios';

/** Starts an investigation from an alert, then opens its workspace. */
export function NewInvestigation() {
  const [open, setOpen] = useState(false);
  const [scenario, setScenario] = useState<string>(scenarios[0].value);
  const [alert, setAlert] = useState<string>(scenarios[0].alert);
  const [busy, setBusy] = useState(false);
  const navigate = useNavigate();
  const queries = useQueryClient();

  const choose = (value: string | null) => {
    const chosen = scenarios.find((s) => s.value === value);
    if (!chosen) return;
    setScenario(chosen.value);
    setAlert(chosen.alert);
  };

  const start = async () => {
    setBusy(true);
    try {
      const { data, error } = await createInvestigation({ body: { scenario, alert: alert.trim() } });
      if (error !== undefined || !data) {
        toast.add({ title: 'The investigation was not started', description: problemText(error, 'The API did not answer.'), type: 'error' });
        return;
      }
      setOpen(false);
      await queries.invalidateQueries({ queryKey: ['investigations'] });
      await navigate({ to: '/investigations/$id', params: { id: data.investigationId } });
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger render={<Button />}>
        <PlusIcon data-icon="inline-start" />
        New investigation
      </DialogTrigger>
      <DialogContent className="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>New investigation</DialogTitle>
          <DialogDescription>The SOC manager agent starts at once and asks you before any containment.</DialogDescription>
        </DialogHeader>
        <form
          id="new-investigation"
          onSubmit={(event) => {
            event.preventDefault();
            if (alert.trim()) void start();
          }}
        >
          <FieldGroup>
            <Field>
              <FieldLabel htmlFor="scenario">Data set</FieldLabel>
              <Select items={scenarios.map(({ value, label }) => ({ value, label }))} value={scenario} onValueChange={choose}>
                <SelectTrigger id="scenario" className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectGroup>
                    {scenarios.map((s) => (
                      <SelectItem key={s.value} value={s.value}>
                        {s.label}
                      </SelectItem>
                    ))}
                  </SelectGroup>
                </SelectContent>
              </Select>
              <FieldDescription>The simulated telemetry the agents' tools read in this version.</FieldDescription>
            </Field>
            <Field>
              <FieldLabel htmlFor="alert">Alert</FieldLabel>
              <Textarea id="alert" rows={4} value={alert} onChange={(e) => setAlert(e.target.value)} required maxLength={8000} />
            </Field>
          </FieldGroup>
        </form>
        <DialogFooter>
          <DialogClose render={<Button variant="outline" />}>Cancel</DialogClose>
          <Button type="submit" form="new-investigation" disabled={busy || !alert.trim()}>
            {busy && <Spinner data-icon="inline-start" />}
            Start investigation
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
