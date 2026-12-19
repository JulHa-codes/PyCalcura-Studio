"""Decision trees for classes and numbers, and support vector machines for two or more classes."""

import numpy as np

from .catalog import _integer
from .container_types_m26 import CellArray
from .statistical_classification import _classifier_data, _prediction
from .statistical_learning import _observations, _outputs, _sample_vector
from .text_chars_m26 import char


def _class_labels(classes, indices):
    """Predicted classes as a numeric column, or as text objects."""
    names = np.asarray(classes, dtype=object)
    if all(isinstance(v, (bool, int, float, np.number, np.bool_)) for v in names):
        values = np.append(names.astype(float), np.nan)
        return values[indices].reshape(-1, 1)
    labels = np.empty((len(indices), 1), dtype=object)
    labels[:, 0] = [str(names[k]) if k >= 0 else "" for k in indices]
    return labels


def _names(values, count):
    if values is None:
        return [f"x{k + 1}" for k in range(count)]
    from .text_m41 import _texts

    names = _texts(values, "Predictor names")
    if len(names) != count:
        raise ValueError("Supply one name per predictor")
    return names


# ---------------------------------------------------------------- trees

def _split_scores(y, w, criterion, classes):
    """Weighted impurity on the left and right of every position of the ordered samples."""
    if classes:
        mass = np.zeros((len(y), classes))
        mass[np.arange(len(y)), y] = w
        left = np.cumsum(mass, axis=0)[:-1]
        right = left[-1] + mass[-1] - left
        totals = left.sum(axis=1), right.sum(axis=1)
        if criterion == "deviance":
            def part(m, total):
                with np.errstate(divide="ignore", invalid="ignore"):
                    logs = np.where(m > 0, m * np.log2(m / total[:, None]), 0)
                return -logs.sum(axis=1)
        else:
            def part(m, total):
                return total - (m ** 2).sum(axis=1) / np.where(total > 0, total, 1)
        return part(left, totals[0]) + part(right, totals[1])
    count, first, second = np.cumsum(w), np.cumsum(w * y), np.cumsum(w * y * y)
    left = second[:-1] - first[:-1] ** 2 / count[:-1]
    rest = count[-1] - count[:-1], first[-1] - first[:-1], second[-1] - second[:-1]
    return left + rest[2] - rest[1] ** 2 / rest[0]


def _impurity(y, w, criterion, classes):
    if classes:
        share = np.bincount(y, weights=w, minlength=classes)
        total = share.sum()
        if criterion == "deviance":
            share = share[share > 0]
            return float(-(share * np.log2(share / total)).sum())
        return float(total - (share ** 2).sum() / total)
    mean = np.average(y, weights=w)
    return float((w * (y - mean) ** 2).sum())


def _grow(x, y, w, classes, criterion, leaf, parent, splits):
    """Nodes [feature, limit, left, right, value, size, gain] with the best splits first."""
    nodes, waiting = [], []

    def value(index):
        if classes:
            mass = np.bincount(y[index], weights=w[index], minlength=classes)
            return mass / mass.sum()
        return float(np.average(y[index], weights=w[index]))

    def add(index):
        nodes.append([-1, np.nan, -1, -1, value(index), len(index), 0.0])
        number = len(nodes) - 1
        base = _impurity(y[index], w[index], criterion, classes)
        best = None
        if len(index) >= max(parent, 2 * leaf) and base > 1e-12 * w.sum():
            for feature in range(x.shape[1]):
                order = index[np.argsort(x[index, feature], kind="stable")]
                column = x[order, feature]
                allowed = np.flatnonzero(column[1:] > column[:-1])
                allowed = allowed[(allowed + 1 >= leaf) & (len(order) - allowed - 1 >= leaf)]
                if not allowed.size:
                    continue
                scores = _split_scores(y[order], w[order], criterion, classes)[allowed]
                k = int(np.argmin(scores))
                gain = base - scores[k]
                if best is None or gain > best[0] + 1e-12 * max(base, 1e-300):
                    place = allowed[k]
                    best = gain, feature, (column[place] + column[place + 1]) / 2, order[:place + 1], order[place + 1:]
        if best is not None and best[0] > 1e-12 * base:
            waiting.append((number, best))

    add(np.arange(len(y)))
    used = 0
    while waiting and used < splits:
        position = max(range(len(waiting)), key=lambda k: waiting[k][1][0]) if splits < len(y) - 1 else 0
        number, (gain, feature, limit, left, right) = waiting.pop(position)
        used += 1
        nodes[number][0], nodes[number][1], nodes[number][6] = feature, limit, gain
        nodes[number][2] = len(nodes)
        add(left)
        nodes[number][3] = len(nodes)
        add(right)
    return nodes


class _Tree:
    """Shared parts of both kinds of trees."""

    def _build(self, nodes, names, size):
        self._nodes = nodes
        self.PredictorNames = CellArray((1, len(names)), [char(n) for n in names])
        self._names = names
        self.NumNodes = float(len(nodes))
        self.NumObservations = float(size)

    @property
    def IsBranchNode(self):
        return np.array([[node[0] >= 0] for node in self._nodes])

    @property
    def Children(self):
        return np.array([[node[2] + 1.0, node[3] + 1.0] for node in self._nodes])

    @property
    def CutPoint(self):
        return np.array([[node[1]] for node in self._nodes], dtype=float)

    def _leaves(self, xnew):
        query, complete = _prediction(xnew, len(self._names))
        leaves = np.zeros(len(query), dtype=int)
        active = np.arange(len(query))
        while active.size:
            feature = np.array([self._nodes[k][0] for k in leaves[active]])
            active = active[feature >= 0]
            feature = feature[feature >= 0]
            if not active.size:
                break
            rows = [self._nodes[k] for k in leaves[active]]
            values = query[active, feature]
            larger = np.array([self._nodes[r[2]][5] >= self._nodes[r[3]][5] for r in rows])
            left = np.where(np.isnan(values), larger, values < np.array([r[1] for r in rows]))
            leaves[active] = np.where(left, [r[2] for r in rows], [r[3] for r in rows])
        return leaves

    def predictorImportance(self):
        """Impurity removed by the splits of each predictor, divided by the number of splits."""
        total = np.zeros((1, len(self._names)))
        for node in self._nodes:
            if node[0] >= 0:
                total[0, node[0]] += node[6]
        return total / max(1, sum(node[0] >= 0 for node in self._nodes)) / self._weight

    def view(self, *options):
        """Print the rules of the tree."""
        print(self)

    def __str__(self):
        lines = [self._headline]
        width = len(str(len(self._nodes)))
        for k, node in enumerate(self._nodes):
            if node[0] >= 0:
                name = self._names[node[0]]
                text = f"if {name}<{node[1]:.6g} then node {node[2] + 1} elseif {name}>={node[1]:.6g} then node " \
                       f"{node[3] + 1} else {self._value(self._nodes[k])}"
            else:
                text = f"{self._word} = {self._value(node)}"
            lines.append(f"{k + 1:>{width}}  {text}")
        return "\n".join(lines)

    __repr__ = __str__


class ClassificationTree(_Tree):
    """Binary decision tree with a class in each leaf."""

    _headline, _word = "Decision tree for classification", "class"

    def _value(self, node):
        return str(self.ClassNames.ravel()[int(np.argmax(node[4]))])

    def predict(self, x, *, nargout=1):
        """Return the class of each row, and the class shares of its leaf as second output."""
        leaves = self._leaves(x)
        scores = np.array([self._nodes[k][4] for k in leaves]).reshape(len(leaves), -1)
        labels = _class_labels(self.ClassNames.ravel(), np.argmax(scores, axis=1))
        return _outputs(nargout, labels, scores, leaves.reshape(-1, 1) + 1.0)


class RegressionTree(_Tree):
    """Binary decision tree with a number in each leaf."""

    _headline, _word = "Decision tree for regression", "fit"

    def _value(self, node):
        return f"{node[4]:.6g}"

    def predict(self, x, *, nargout=1):
        """Return the mean response of the leaf of each row."""
        leaves = self._leaves(x)
        return _outputs(nargout, np.array([[self._nodes[k][4]] for k in leaves]), leaves.reshape(-1, 1) + 1.0)


def _tree_sizes(MinLeafSize, MinParentSize, MaxNumSplits, count):
    leaf = _integer(MinLeafSize, 1, "MinLeafSize")
    parent = max(_integer(MinParentSize, 1, "MinParentSize"), 2 * leaf)
    return leaf, parent, count - 1 if MaxNumSplits is None else _integer(MaxNumSplits, 0, "MaxNumSplits")


def fitctree(x, y, *, MaxNumSplits=None, MinLeafSize=1, MinParentSize=10, SplitCriterion="gdi", Prior="empirical",
             Weights=None, PredictorNames=None):
    """Fit a decision tree that assigns classes from numeric predictors, one row per observation.

    SplitCriterion is 'gdi' (Gini index) or 'deviance' (entropy). Use model.predict(x) or predict(model, x)
    for new rows and print(model) for the rules. The tree is not pruned; limit it with MaxNumSplits or
    MinLeafSize.

    Example: predict(fitctree([1, 2, 3, 4, 5, 6], ['a', 'a', 'a', 'b', 'b', 'b'], MinParentSize=2), [2.2, 5.1])
    """
    if SplitCriterion not in ("gdi", "deviance"):
        raise ValueError("SplitCriterion must be 'gdi' or 'deviance'")
    values, codes, w, classes, priors, counts = _classifier_data(x, y, Prior, Weights)
    w = w * (priors / counts)[codes]
    sizes = _tree_sizes(MinLeafSize, MinParentSize, MaxNumSplits, len(values))
    model = ClassificationTree()
    model.ClassNames = np.asarray(classes, dtype=object).reshape(-1, 1)
    model._weight = w.sum()
    model._build(_grow(values, codes, w, len(classes), SplitCriterion, *sizes),
                 _names(PredictorNames, values.shape[1]), len(values))
    return model


def fitrtree(x, y, *, MaxNumSplits=None, MinLeafSize=1, MinParentSize=10, Weights=None, PredictorNames=None):
    """Fit a decision tree that predicts numbers from numeric predictors, one row per observation.

    Splits reduce the squared error. Use model.predict(x) or predict(model, x) for new rows.

    Example: predict(fitrtree([1, 2, 3, 4], [1, 1, 5, 5], MinParentSize=2), [1.5, 3.5])
    """
    values = _observations(x, column_vector=True)
    response = _sample_vector(y, "Response").astype(float)
    w = np.ones(len(response)) if Weights is None else _sample_vector(Weights, "Weights").astype(float)
    if not len(values) == len(response) == len(w) or np.any(w < 0):
        raise ValueError("Supply one response and one nonnegative weight per observation")
    keep = np.isfinite(response) & ~np.isnan(values).any(axis=1) & (w > 0)
    values, response, w = values[keep], response[keep], w[keep]
    if not len(values):
        raise ValueError("At least one complete observation is required")
    sizes = _tree_sizes(MinLeafSize, MinParentSize, MaxNumSplits, len(values))
    model = RegressionTree()
    model._weight = w.sum()
    model._build(_grow(values, response, w, 0, "mse", *sizes), _names(PredictorNames, values.shape[1]), len(values))
    return model


# ---------------------------------------------------------------- support vector machines

def _kernel(a, b, name, scale, order):
    a, b = a / scale, b / scale
    if name == "linear":
        return a @ b.T
    if name == "polynomial":
        return (1 + a @ b.T) ** order
    squares = (a ** 2).sum(axis=1)[:, None] + (b ** 2).sum(axis=1) - 2 * a @ b.T
    return np.exp(-np.maximum(squares, 0))


def _train(kernel, signs, limits, tolerance, iterations):
    """Dual coefficients and bias by pairwise updates with second-order selection."""
    count = len(signs)
    alpha, gradient = np.zeros(count), -np.ones(count)
    diagonal = kernel.diagonal()
    for step in range(iterations):
        up = np.where(signs > 0, alpha < limits, alpha > 0)
        down = np.where(signs > 0, alpha > 0, alpha < limits)
        score = -signs * gradient
        i = int(np.argmax(np.where(up, score, -np.inf)))
        low = np.min(np.where(down, score, np.inf))
        if score[i] - low < tolerance:
            break
        difference = score[i] - score
        curve = np.maximum(diagonal[i] + diagonal - 2 * kernel[i], 1e-12)
        j = int(np.argmin(np.where(down & (difference > 0), -difference ** 2 / curve, np.inf)))
        change = difference[j] / curve[j]
        # alpha_i moves by signs_i * change and alpha_j by -signs_j * change within their limits
        change = min(change, limits[i] - alpha[i] if signs[i] > 0 else alpha[i],
                     alpha[j] if signs[j] > 0 else limits[j] - alpha[j])
        alpha[i] += signs[i] * change
        alpha[j] -= signs[j] * change
        alpha[[i, j]] = np.clip(alpha[[i, j]], 0, limits[[i, j]])
        gradient += signs * change * (kernel[i] - kernel[j])
    free = (alpha > 1e-9 * limits) & (alpha < limits * (1 - 1e-9))
    score = -signs * gradient
    if free.any():
        bias = score[free].mean()
    else:
        up = np.where(signs > 0, alpha < limits, alpha > 0)
        down = np.where(signs > 0, alpha > 0, alpha < limits)
        bias = (np.max(score[up], initial=-np.inf) + np.min(score[down], initial=np.inf)) / 2
    return alpha, bias, step + 1 < iterations


class SupportVectorClassifier:
    """Support vector machine for two classes."""

    def margin(self, x):
        """Signed distance function; positive values belong to the second class."""
        query, complete = _prediction(x, self.SupportVectors.shape[1])
        query = (query - self.Mu) / self.Sigma
        score = np.full(len(query), np.nan)
        if complete.any():
            values = _kernel(query[complete], self.SupportVectors, self.KernelFunction, self.KernelScale, self._order)
            score[complete] = values @ (self.Alpha * self.SupportVectorLabels).ravel() + self.Bias
        return score

    def predict(self, x, *, nargout=1):
        """Return the class of each row, and the scores of both classes as second output."""
        score = self.margin(x)
        index = np.where(np.isnan(score), -1, (score >= 0).astype(int))
        return _outputs(nargout, _class_labels(self.ClassNames.ravel(), index), np.column_stack((-score, score)))

    @property
    def Beta(self):
        if self.KernelFunction != "linear":
            return np.zeros((0, 0))
        return (self.SupportVectors.T @ (self.Alpha * self.SupportVectorLabels)) / self.KernelScale ** 2

    def __repr__(self):
        return f"SupportVectorClassifier({self.KernelFunction}, {len(self.Alpha)} support vectors)"


_KERNELS = {"linear": "linear", "gaussian": "gaussian", "rbf": "gaussian", "polynomial": "polynomial"}


def fitcsvm(x, y, *, KernelFunction="linear", KernelScale=1, PolynomialOrder=3, BoxConstraint=1, Standardize=False,
            Prior="empirical", Weights=None, KKTTolerance=1e-3, IterationLimit=1000000):
    """Fit a support vector machine for two classes of numeric observations.

    KernelFunction is 'linear', 'rbf' (or 'gaussian') or 'polynomial'. KernelScale divides the predictors;
    'auto' takes the median distance between observations. Use model.predict(x) or predict(model, x).

    Example: predict(fitcsvm([[0, 0], [0, 1], [3, 3], [4, 3]], ['a', 'a', 'b', 'b']), [[0.2, 0.3], [3, 4]])
    """
    name = _KERNELS.get(str(KernelFunction).casefold())
    if name is None:
        raise ValueError("KernelFunction must be 'linear', 'rbf', 'gaussian' or 'polynomial'")
    values, codes, w, classes, priors, counts = _classifier_data(x, y, Prior, Weights)
    if len(classes) != 2:
        raise ValueError("fitcsvm separates two classes; use fitcecoc for more")
    if len(values) > 10000:
        raise ValueError("At most 10000 observations are supported")
    box, tolerance = float(BoxConstraint), float(KKTTolerance)
    if not box > 0 or not tolerance > 0:
        raise ValueError("BoxConstraint and KKTTolerance must be positive")
    center, spread = np.zeros(values.shape[1]), np.ones(values.shape[1])
    if Standardize:
        center = np.average(values, axis=0, weights=w)
        spread = np.sqrt(np.average((values - center) ** 2, axis=0, weights=w))
        spread = np.where(spread > 0, spread, 1)
    data = (values - center) / spread
    if isinstance(KernelScale, str):
        if KernelScale != "auto":
            raise ValueError("KernelScale must be a positive number or 'auto'")
        sample = data[np.linspace(0, len(data) - 1, min(len(data), 500)).astype(int)]
        squares = ((sample[:, None] - sample[None]) ** 2).sum(axis=2)
        KernelScale = float(np.sqrt(np.median(squares[squares > 0]))) if (squares > 0).any() else 1.0
    scale = float(KernelScale)
    if not scale > 0:
        raise ValueError("KernelScale must be a positive number or 'auto'")
    weights = w * (priors / counts)[codes]
    limits = box * weights * len(values) / weights.sum()
    order = _integer(PolynomialOrder, 1, "PolynomialOrder")
    signs = np.where(codes == 1, 1.0, -1.0)
    alpha, bias, converged = _train(_kernel(data, data, name, scale, order), signs, limits, tolerance,
                                    _integer(IterationLimit, 1, "IterationLimit"))
    used = alpha > 1e-8 * limits
    model = SupportVectorClassifier()
    model.ClassNames = np.asarray(classes, dtype=object).reshape(-1, 1)
    model.Alpha, model.Bias = alpha[used].reshape(-1, 1), float(bias)
    model.SupportVectors, model.SupportVectorLabels = data[used], signs[used].reshape(-1, 1)
    model.IsSupportVector, model.BoxConstraints = used.reshape(-1, 1), limits.reshape(-1, 1)
    model.KernelFunction, model.KernelScale, model._order = name, scale, order
    model.Mu, model.Sigma = center, spread
    model.NumObservations, model.Converged = float(len(values)), bool(converged)
    if not converged:
        print("Warning: fitcsvm reached its iteration limit")
    return model


class PairwiseClassifier:
    """Several classes separated by one support vector machine per pair."""

    def predict(self, x, *, nargout=1):
        """Return the class of each row, and the share of won pairs of each class as second output."""
        votes = None
        for (a, b), learner in zip(self._pairs, self.BinaryLearners):
            score = learner.margin(x)
            if votes is None:
                votes = np.zeros((len(score), len(self.ClassNames)))
                missing = np.isnan(score)
            win = np.clip(np.nan_to_num(score), -1, 1)  # small margins count less, which also settles ties
            votes[:, b] += (1 + win) / 2
            votes[:, a] += (1 - win) / 2
        index = np.where(missing, -1, np.argmax(votes, axis=1))
        return _outputs(nargout, _class_labels(self.ClassNames.ravel(), index), votes / max(1, len(self.ClassNames) - 1))

    def __repr__(self):
        return f"PairwiseClassifier({len(self.ClassNames)} classes, {len(self.BinaryLearners)} learners)"


def fitcecoc(x, y, **options):
    """Fit a classifier for two or more classes from one support vector machine per pair of classes.

    The options are those of fitcsvm. Use model.predict(x) or predict(model, x).

    Example: predict(fitcecoc([0, 1, 5, 6, 10, 11], ['a', 'a', 'b', 'b', 'c', 'c']), [0.5, 5.5, 12])
    """
    weights = options.pop("Weights", None)
    values, codes, w, classes, _, _ = _classifier_data(x, y, "empirical", weights)
    model = PairwiseClassifier()
    model.ClassNames = np.asarray(classes, dtype=object).reshape(-1, 1)
    model._pairs = [(a, b) for a in range(len(classes)) for b in range(a + 1, len(classes))]
    model.BinaryLearners = []
    for a, b in model._pairs:
        rows = (codes == a) | (codes == b)
        model.BinaryLearners.append(fitcsvm(values[rows], (codes[rows] == b).astype(float), Weights=w[rows], **options))
    return model


def statistics_trees_m41_functions():
    return (fitctree, fitrtree, fitcsvm, fitcecoc)
