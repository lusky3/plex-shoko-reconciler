export interface FactoryTaskSpec {
  id: string;
  title: string;
  acceptanceCriteria: readonly string[];
}

export function validateTaskSpec(spec: FactoryTaskSpec): { valid: boolean; errors: string[] } {
  const errors: string[] = [];
  if (!spec.id || spec.id.trim().length === 0) {
    errors.push("Task ID is required.");
  }
  if (!spec.title || spec.title.trim().length < 3) {
    errors.push("Task title must be at least 3 characters.");
  }
  if (!Array.isArray(spec.acceptanceCriteria) || spec.acceptanceCriteria.length === 0) {
    errors.push("At least one acceptance criterion is required before implementation.");
  } else if (spec.acceptanceCriteria.some((item) => item.trim().length === 0)) {
    errors.push("Acceptance criteria cannot contain empty strings.");
  }

  return {
    valid: errors.length === 0,
    errors
  };
}
