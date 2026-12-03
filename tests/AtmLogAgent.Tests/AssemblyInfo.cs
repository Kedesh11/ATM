using Xunit;

// Plusieurs classes de test positionnent la variable d'environnement ATMAGENT_DATA_DIR, qui est
// globale au processus : exécutées en parallèle, elles se piétinent et lisent le dossier d'un autre.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
